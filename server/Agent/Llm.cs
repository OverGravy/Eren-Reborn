// L'UNICO punto che parla con LM Studio: ILlm (vero e finto dei test), client del pacchetto OpenAI, gestione del comando lms.
// il resto del codice vede solo LlmMessage e LlmReply: non consoce i tipi del pacchetto

#pragma warning disable OPENAI001 // perchè reasoning effort è in beta nel pacchetto OpenAi

using System.ClientModel;
using System.ClientModel.Primitives;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;

namespace Eren.Server;



// ruoli che il modello può assumere
public enum LlmRole { System, User, Assistant, Tool }

// RICHIESTA

///<summary> Un messaggio dalla conversazione da mandare al modello </summary>
public sealed record LlmMessage(LlmRole Role, string Text)
{
    ///<summary> Messaggio Assistant: le chiamate agli strumenti che il modello aveva chiesto (vanno rimandate al modello insime ai risultati), </summary>
    public IReadOnlyList<LlmToolCall> ToolCalls { get; init; } = [];

    public string? ToolCallId { get; init; }

    /// <summary>Il risultato di uno strumento, da rimandare al modello.</summary>
    public static LlmMessage ToolResult(string toolCallId, string text) => new(LlmRole.Tool, text) { ToolCallId = toolCallId };

}

/// <summary>Uno strumento offerto al modello: nome, a cosa serve e lo schema JSON dei suoi parametri (il chat_id non ci sta MAI).</summary>
public sealed record LlmTool(string Name, string Description, string ParametersJson);

/// <summary>Una chiamata a uno strumento chiesta dal modello. Il modello NON esegue nulla: chiede, e il codice decide se e come fare.</summary>
public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

// RISPOSTA

// <summary>La risposta del modello: testo, token generati e tempo impiegato (per il log e per capire quanto costa il thinking).</summary>
public sealed record LlmReply(string Text, int OutputTokens, TimeSpan Elapsed)
{
    /// <summary> Gli strumenti che il modello chiede di usare (vuto = ha risposto a parole) </sumamry>
    public IReadOnlyList<LlmToolCall> ToolCalls { get; init; } = [];
}

// EXEPTIONS

/// <summary>Il modello non ha risposto (LM Studio spento, modello non caricato, tempo scaduto, risposta vuota).</summary>
public sealed class LlmException(string message, Exception? inner = null, string? userMessage = null) : Exception(message, inner)
{
    /// <summary>Se c'è, è il testo da mandare in chat al posto della frase di cortesia della chat (per esempio "non sono riuscito a creare il promemoria, riprova…").</summary>
    public string? UserMessage { get; } = userMessage;
}

/// <summary>
/// interfaccia classe Llm, deve per forza avere completeAsync
/// </summary>
public interface ILlm
{
    /// <summary>
    /// Manda la conversazione al modello. thinking=false lo spegne (più veloce, ma sbaglia di più gli strumenti).
    /// tools: gli strumenti che il modello può chiedere di usare (null o vuoto = nessuno). Mai "tool_choice=required": il modello può sempre rifiutare.
    /// </summary>
    Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default, IReadOnlyList<LlmTool>? tools = null);
}

public sealed class Llm(IOptions<LmStudioSettings> options, LmStudio lmStudio, ILogger<Llm> logger) : ILlm
{

    private readonly LmStudioSettings _settings = options.Value;
    private readonly ChatClient _client = CreateClient(options.Value);

    private static ChatClient CreateClient(LmStudioSettings settings) =>
        new(settings.Model, new ApiKeyCredential("lm-studio"), new OpenAIClientOptions // LM Studio non controlla la chiave: ne serve una qualsiasi
        {
            Endpoint = new Uri(settings.BaseUrl),
            RetryPolicy = new ClientRetryPolicy(0), // niente ritentativi automatici nascosti: i tentativi si decidono nel nostro codice
            NetworkTimeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
        });


    public async Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default, IReadOnlyList<LlmTool>? tools = null)
    {

        var chat = messages.Select<LlmMessage, ChatMessage>(m => m.Role switch
        {

            LlmRole.System => new SystemChatMessage(m.Text),
            LlmRole.User => new UserChatMessage(m.Text),
            LlmRole.Tool => new ToolChatMessage(m.ToolCallId, m.Text),
            _ => ToAssistantMessage(m),
        }).ToList();

        var completionOptions = new ChatCompletionOptions();
        if (!thinking)
        {
            completionOptions.ReasoningEffortLevel = ChatReasoningEffortLevel.None; // spengo così il thinking in LM studio
        }

        // costruzione degli strumenti offerti. NIENTE ToolChoice: il modello decide se usarli e può rifiutare un ordine nascosto in un messaggio (prompt injection)
        foreach (var tool in tools ?? [])
            completionOptions.Tools.Add(ChatTool.CreateFunctionTool(tool.Name, tool.Description, BinaryData.FromString(tool.ParametersJson)));


        var timer = Stopwatch.StartNew();

        // CHIAMATA AL MODELLO 
        ChatCompletion completion;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // costruzione risposya 
                completion = (await _client.CompleteChatAsync(chat, completionOptions, cancellation)).Value;

                // LM Studio risponde con il modello caricato anche se ne è stato chiesto un altro: si controlla chi ha risposto davvero
                if (attempt == 1 && _settings.ManageLmStudio && !IsChosenModel(completion.Model))
                {
                    logger.LogWarning("Ha risposto un modello diverso da quello scelto (scelto {Expected}, risposto {Answered}): lo sostituisco",
                        _settings.Model, completion.Model);
                    if (await lmStudio.EnsureReadyAsync(cancellation))
                        continue; // modello sostituito: si rifà la domanda
                }
                break;
            }
            catch (Exception error) when (attempt == 1 && _settings.ManageLmStudio && IsNotReady(error))
            {
                // primo tentativo fallito perché LM Studio non è pronto: lo si prepara e si riprova UNA volta (se la preparazione fallisce, l'errore esce da qui)
                logger.LogWarning("LM Studio non è pronto ({ErrorType}): avvio il server e carico il modello", error.GetType().Name);
                // se non va a buon fine si assicura che LM studio sia avviato 
                await lmStudio.EnsureReadyAsync(cancellation);
            }
            catch (Exception error) when (error is HttpRequestException or ClientResultException || (error is OperationCanceledException && !cancellation.IsCancellationRequested)) // tempo scaduto, non annullata da noi)
            {
                // il testo dell'errore resta nel log: nella chat va solo la frase di cortesia (la sceglie chi ci chiama)
                logger.LogWarning("LM Studio non ha risposto: {ErrorType}: {Message}", error.GetType().Name, error.Message);
                throw new LlmException("LM Studio non ha risposto", error);
            }
        }
        timer.Stop();

        // ANALISI RISPOSTA DEL MODELLO E COSTRUZIONE DELLA REPLY 

        // estrazione del testo della risposya
        var text = completion.Content.Count > 0 ? completion.Content[0].Text.Trim() : "";
        // costruzione dell'LlmToolCall da aggiungere alla reply 
        var toolCalls = completion.ToolCalls.Select(call => new LlmToolCall(call.Id, call.FunctionName, call.FunctionArguments.ToString())).ToList();

        // loggo tutte le informazioni sulla risposta interessanti (compresi gli struenti chiamati)
        logger.LogInformation("Risposta del modello: {Tokens} token in {Seconds:F1}s, thinking={Thinking}, fine={Finish}, strumenti=[{Tools}]",
            completion.Usage.OutputTokenCount, timer.Elapsed.TotalSeconds, thinking, completion.FinishReason, string.Join(", ", toolCalls.Select(c => c.Name)));

        // con il thinking acceso un contesto piccolo può finire prima della risposta vera: testo vuoto = errore, non risposta
        if (text.Length == 0 && toolCalls.Count == 0)
            throw new LlmException($"Risposta vuota (motivo di fine: {completion.FinishReason})");

        return new LlmReply(text, completion.Usage.OutputTokenCount, timer.Elapsed) { ToolCalls = toolCalls };
    }

    // funzione che gestisce un messaggio del modello contenente solo testo oppure chiamata agli strumenti che aveva chiesto 
    private static AssistantChatMessage ToAssistantMessage(LlmMessage message)
    {
        // nessun tool chiamato 
        if (message.ToolCalls.Count == 0)
        {
            return new AssistantChatMessage(message.Text);
        }


        var assistant = new AssistantChatMessage(message.ToolCalls.Select(call => ChatToolCall.CreateFunctionToolCall(call.Id, call.Name, BinaryData.FromString(call.ArgumentsJson))).ToList());

        // se c'è del testo 
        if (message.Text.Length > 0)
        {
            assistant.Content.Add(ChatMessageContentPart.CreateTextPart(message.Text));
        }

        return assistant;
    }


    // vero se il modello che ha risposto è quello scelto in LmStudio:Model. Il suffisso "@variante" (es. @q4_k_m) e le maiuscole non contano.
    // Se la risposta non dice il modello non si può sapere: si accetta.
    private bool IsChosenModel(string? answered) =>
        string.IsNullOrEmpty(answered)
        || string.Equals(BaseName(answered), BaseName(_settings.Model), StringComparison.OrdinalIgnoreCase);

    private static string BaseName(string model) => model.Split('@')[0];

    // "non pronto" = server spento (connessione rifiutata) o nessun modello caricato (LM Studio risponde 400 "No models loaded", o 404).
    // Il tempo scaduto NON è "non pronto": il modello c'è ma è lento, ricaricarlo non servirebbe.
    // Il testo del 400 sta nel corpo della risposta: il pacchetto non lo mette nel messaggio dell'eccezione.
    private static bool IsNotReady(Exception error) => error switch
    {
        HttpRequestException => true,
        // il pacchetto OpenAI avvolge gli errori di rete (connessione rifiutata: server spento) in una ClientResultException senza codice HTTP
        ClientResultException { InnerException: HttpRequestException } => true,
        ClientResultException { Status: 404 } => true,
        ClientResultException { Status: 400 } bad => bad.GetRawResponse()?.Content.ToString()
            .Contains("No models loaded", StringComparison.OrdinalIgnoreCase) == true,
        _ => false,
    };
}

/// <summary>
/// Prepara LM Studio con il comando lms: server acceso e modello giusto caricato (contesto, parallelo, GPU).
/// Solo su 127.0.0.1, un'operazione alla volta (lock), nessuna shell: gli argomenti si passano uno per uno.
/// </summary>
public sealed class LmStudio(IOptions<LmStudioSettings> options, ILogger<LmStudio> logger)
{
    private readonly LmStudioSettings _settings = options.Value;
    private readonly SemaphoreSlim _lock = new(1, 1);

    // il caricamento di un modello di 6Gb o più può dirare un pò . oltre un certo tempo lms si rompe
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(3);

    private sealed record LmsResult(int ExitCode, string Output, string Error);

    /// <summary>
    /// Controlla che il server sia acceso e che sia caricato il modello scelto in LmStudio:Model, con contesto e parallelo delle impostazioni;
    /// se non è così sistema le cose. Restituisce true se ha cambiato qualcosa (server avviato o modello ricaricato), false se era già tutto a posto.
    /// </summary>
    public async Task<bool> EnsureReadyAsync(CancellationToken cancellation = default)
    {
        // url a cui chiamare LMS
        var uri = new Uri(_settings.BaseUrl);

        if (!uri.IsLoopback)
            throw new LlmException("LM Studio si gestisce solo su 127.0.0.1");

        await _lock.WaitAsync(cancellation); // se due richieste arrivano insiem, la seconda aspetta
        var changed = false;
        try
        {
            // 1) il server è acceso?
            var status = await RunLmsAsync(["server", "status", "--json"], cancellation);
            if (!IsServerRunning(status.Output))
            {
                logger.LogInformation("LM Studio: avvio il server sulla porta {Port}", uri.Port);
                var start = await RunLmsAsync(["server", "start", "--port", uri.Port.ToString(), "--bind", "127.0.0.1"], cancellation);
                if (start.ExitCode != 0)
                    throw new LlmException($"lms server start non è riuscito (codice {start.ExitCode}): {start.Error}");
                changed = true;
            }
            // 2) il modello giusto è già caricato, con questi parametri?
            var loaded = await RunLmsAsync(["ps", "--json"], cancellation);
            if (IsModelLoaded(loaded.Output))
                return changed;

            // 3) altrimenti: si scarica tutto (la GPU da 8 GB non tiene due modelli) e si carica il nostro
            logger.LogInformation("LM Studio: carico il modello (contesto {Context}, parallelo {Parallel}, gpu {Gpu})",
                _settings.ContextLength, _settings.Parallel, _settings.Gpu);
            await RunLmsAsync(["unload", "--all"], cancellation); // se non c'era nulla da scaricare può dare errore: non importa
            var load = await RunLmsAsync(
            [
                "load", _settings.Model,
                "--gpu", _settings.Gpu,
                "--context-length", _settings.ContextLength.ToString(),
                "--parallel", _settings.Parallel.ToString(),
                "--identifier", _settings.Model,
                "--yes",
            ], cancellation);
            if (load.ExitCode != 0)
                throw new LlmException($"lms load non è riuscito (codice {load.ExitCode}): {load.Error}");

            logger.LogInformation("LM Studio: modello caricato");
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }


    // l'output di "lms server status --json" è {"running":true,"port":1234}
    private static bool IsServerRunning(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("running", out var running) && running.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // l'output di "lms ps --json" è una lista di modelli caricati, ognuno con identifier, modelKey, contextLength e parallel
    private bool IsModelLoaded(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            var loadedNames = new List<string>();
            foreach (var model in document.RootElement.EnumerateArray())
            {
                var identifier = model.TryGetProperty("identifier", out var id) ? id.GetString() : null;
                var modelKey = model.TryGetProperty("modelKey", out var key) ? key.GetString() : null;
                loadedNames.Add(identifier ?? modelKey ?? "?");

                // è il modello scelto in LmStudio:Model (per identificatore o per nome del modello)?
                if (identifier != _settings.Model && modelKey != _settings.Model)
                    continue;

                if (model.TryGetProperty("contextLength", out var context) && context.GetInt32() == _settings.ContextLength
                    && model.TryGetProperty("parallel", out var parallel) && parallel.GetInt32() == _settings.Parallel)
                    return true;

                logger.LogInformation("LM Studio: il modello scelto ({Model}) è caricato con contesto o parallelo diversi da quelli delle impostazioni: lo ricarico", _settings.Model);
                return false;
            }

            logger.LogInformation("LM Studio: il modello caricato non è quello scelto (scelto {Expected}, caricati: {Loaded})",
                _settings.Model, loadedNames.Count == 0 ? "nessuno" : string.Join(", ", loadedNames));
            return false;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Lancia "lms ..." e aspetta che finisca. Il comando non passa da una shell: nessuna iniezione possibile.</summary>
    private async Task<LmsResult> RunLmsAsync(string[] arguments, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(_settings.LmsCommand)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new LlmException("Il comando lms non è partito");
        }
        catch (Win32Exception error)
        {
            throw new LlmException($"Comando lms non trovato ({_settings.LmsCommand}): scrivi il percorso completo in LmStudio:LmsCommand", error);
        }

        using (process)
        {
            // si leggono i due flussi SUBITO, altrimenti un comando che scrive molto si blocca con il buffer pieno
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(CommandTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                if (cancellation.IsCancellationRequested)
                    throw;
                throw new LlmException($"Il comando lms {arguments[0]} è durato troppo ed è stato interrotto");
            }

            // "lms server start" lascia un programma in secondo piano che tiene aperti i flussi: dopo la fine del comando si aspetta solo un attimo
            await Task.WhenAny(Task.WhenAll(output, error), Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
            return new LmsResult(process.ExitCode,
                output.IsCompletedSuccessfully ? output.Result : "",
                error.IsCompletedSuccessfully ? error.Result.Trim() : "");
        }
    }
}
