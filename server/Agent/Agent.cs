// Il ciclo modello -> strumento -> modello scritto a mano: il modello CHIEDE gli strumenti, il codice li esegue (dopo averne validato gli argomenti)
// e rimanda i risultati al modello. Al massimo 3 giri di strumenti, poi errore.
// Dopo la risposta controlla le conferme false (Guards.cs) e, se serve, fa UN secondo tentativo.

using Eren.Server.Tools;

namespace Eren.Server;

/// <summary>Il risultato del ciclo: la risposta finale e gli strumenti usati (nome ed esito, mai argomenti o risultati).</summary>
public sealed record AgentResult(string Text, IReadOnlyList<ToolRun> ToolRuns);

public sealed record ToolRun(string Name, bool IsError);

public sealed class Agent(ILlm llm, IEnumerable<ITool> registeredTools, ILogger<Agent> logger, RuntimeStats? stats = null)
{
    public const int MaxRounds = 3;          // giri strumento -> modello
    public const int MaxCallsPerRound = 5;   // richieste di strumenti accettate in un giro

    /// <summary>Tutti gli strumenti registrati: da qui il ToolSelector sceglie quali offrire a ogni domanda.</summary>
    public IReadOnlyList<ITool> Tools => registeredTools.ToList();

    // Il secondo tentativo dopo una conferma falsa. Rimandare la stessa richiesta uguale darebbe la stessa risposta sbagliata (misurato):
    // per questo il secondo tentativo è DIVERSO (thinking acceso, la risposta sbagliata mostrata, questa nota, tutti gli strumenti).
    private const string CorrectionNote =
        "Nota del sistema: nella tua risposta precedente hai detto di aver fatto un'azione, ma non hai chiamato nessuno strumento (oppure lo strumento ha dato un errore): " +
        "quindi l'azione NON è stata fatta. Se l'utente la voleva, chiama adesso lo strumento giusto (chiamalo davvero, senza annunciarlo a parole); se non puoi, dillo. Non dire mai di aver fatto qualcosa che non hai fatto.";

      /// <param name="offeredTools">gli strumenti offerti a questa domanda (scelti dal ToolSelector); se manca, tutti. Un modello può usare SOLO questi: uno strumento non offerto, anche se esiste, per lui è sconosciuto.</param>
    /// <param name="retrySystem">le istruzioni per il secondo tentativo, con le regole di TUTTI gli strumenti (il secondo tentativo li offre tutti); se manca, restano le stesse del primo</param>
    public async Task<AgentResult> RunAsync(IReadOnlyList<LlmMessage> messages, ToolContext context, CancellationToken cancellation,
        IReadOnlyList<ITool>? offeredTools = null, LlmMessage? retrySystem = null)
    {
        var conversation = messages.ToList();    // una copia: ci aggiungiamo richieste e risultati
        var runs = new List<ToolRun>();         // gli strumenti usati (in tutti e due i tentativi)

        var text = await LoopAsync(conversation, (offeredTools ?? Tools).ToList(), thinking: false, context, runs, cancellation);
        var claimed = Guards.FindFalseClaim(text, registeredTools, runs);
        if (claimed is null)
            return new AgentResult(text, runs);

        // CONFERMA FALSA: si riprova UNA volta, con tutti gli strumenti e il thinking acceso. Si riparte da ciò che è già successo (richieste e risultati compresi)
        logger.LogWarning("Conferma falsa: chat={ChatId} strumento={Tool}: secondo tentativo", context.Chat.ChatId, claimed);
        stats?.RecordSecondAttempt();
        if (retrySystem is not null && conversation[0].Role == LlmRole.System)
            conversation[0] = retrySystem;
        conversation.Add(new LlmMessage(LlmRole.Assistant, text));
        conversation.Add(new LlmMessage(LlmRole.User, CorrectionNote));

        text = await LoopAsync(conversation, Tools.ToList(), thinking: true, context, runs, cancellation); // chiamo 
        claimed = Guards.FindFalseClaim(text, registeredTools, runs); // controllo che non ci siano problemi tipo chiamate false
        if (claimed is not null)
        {
            logger.LogWarning("Conferma falsa anche al secondo tentativo: chat={ChatId} strumento={Tool}", context.Chat.ChatId, claimed);
            stats?.RecordFalseConfirmation();
            // in chat va solo una frase di cortesia: quella dello strumento (cosa non è riuscito e cosa fare), se ce l'ha, altrimenti quella della chat
            var giveUp = registeredTools.FirstOrDefault(t => t.Name == claimed)?.Claims.GiveUp;
            throw new LlmException("Il modello dichiara azioni che non ha eseguito", userMessage: giveUp);
        }
        return new AgentResult(text, runs);
    }

    /// <summary>Il ciclo: chiede al modello, esegue gli strumenti che chiede e glieli rimanda, fino alla risposta a parole (max 3 giri).</summary>
    private async Task<string> LoopAsync(List<LlmMessage> conversation, List<ITool> tools, bool thinking, ToolContext context, List<ToolRun> runs, CancellationToken cancellation)
    {
        var offered = tools.Select(t => new LlmTool(t.Name, t.Description, t.ParametersSchema)).ToList(); // quelli offerti 

        for (var round = 0; ; round++)
        {
            var reply = await llm.CompleteAsync(conversation, thinking, cancellation, offered.Count > 0 ? offered : null); // chiamo e mando fli offered se presenti 
            if (reply.ToolCalls.Count == 0)
                return reply.Text;

            if (round == MaxRounds) // se maxo le chiamate lancio l'exeption
                throw new LlmException($"Il modello ha chiesto strumenti per più di {MaxRounds} giri");

            // la richiesta del modello va rimandata com'è, poi un risultato per OGNI richiesta (il formato lo esige)
            conversation.Add(new LlmMessage(LlmRole.Assistant, reply.Text) { ToolCalls = reply.ToolCalls });
            for (var i = 0; i < reply.ToolCalls.Count; i++)
            {
                var call = reply.ToolCalls[i];
                var result = i < MaxCallsPerRound
                    ? await RunToolAsync(tools, call, context, cancellation)
                    : ToolResult.Error($"troppi strumenti in un giro (massimo {MaxCallsPerRound})");
                runs.Add(new ToolRun(call.Name, result.IsError));
                stats?.RecordToolRun(call.Name, result.IsError);
                conversation.Add(LlmMessage.ToolResult(call.Id, result.Text));
            }
        }
    }

    private async Task<ToolResult> RunToolAsync(List<ITool> tools, LlmToolCall call, ToolContext context, CancellationToken cancellation)
    {
        var tool = tools.FirstOrDefault(t => t.Name == call.Name);
        if (tool is null)
        {
            logger.LogWarning("Strumento sconosciuto richiesto: chat={ChatId} strumento={Tool}", context.Chat.ChatId, call.Name);
            return ToolResult.Error("strumento sconosciuto");
        }

        try
        {
            var result = await tool.ExecuteAsync(context, call.ArgumentsJson, cancellation);
            logger.LogInformation("Strumento eseguito: chat={ChatId} strumento={Tool} esito={Outcome}", context.Chat.ChatId, tool.Name, result.IsError ? "errore" : "ok");
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // il dettaglio tecnico non va al modello (e quindi nemmeno in chat) e nel log solo il tipo
            logger.LogWarning("Strumento fallito: chat={ChatId} strumento={Tool} errore={ErrorType}", context.Chat.ChatId, tool.Name, error.GetType().Name);
            return ToolResult.Error("lo strumento non è riuscito a completare l'operazione");
        }
    }
}
