// Il lavoratore delle risposte: prende i lavori dalla coda UNO ALLA VOLTA (c'è una sola GPU), chiede la risposta al modello,
// la pulisce per WhatsApp, la invia al bridge (POST /send) e la salva con l'id vero del messaggio inviato.
// /incoming mette i lavori in coda e risponde subito al bridge: così il bridge non resta fermo ad aspettare il modello.

using System.Diagnostics;
using System.Threading.Channels;
using Eren.Server.Tools;
using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

/// <summary>Un lavoro in coda: rispondere al messaggio con questo id (l'id di WhatsApp) in questa chat.</summary>
public sealed record ReplyJob(string ChatId, string MessageId);

public sealed class ReplyWorker(Channel<ReplyJob> queue, IDbContextFactory<ErenDb> dbFactory, Agent agent, Prompts prompts, BridgeClient bridge, ILogger<ReplyWorker> logger,
    RuntimeStats? stats = null, WorkGate? gate = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            // legge i lavori in ordine di arrivo; se la coda è vuota aspetta senza consumare CPU
            await foreach (var job in queue.Reader.ReadAllAsync(stopping))
            {
                // se la dashboard sta cambiando il modello i lavori aspettano il loro turno
                using var turn = gate is null ? null : await gate.EnterAsync(stopping);
                var started = Stopwatch.GetTimestamp();
                var outcome = JobOutcome.Failed;
                try
                {
                    outcome = await ProcessAsync(job, stopping);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // un lavoro che va male non deve fermare la coda: si scrive nel log e si passa al successivo
                    logger.LogError(error, "Errore inatteso nel lavoro di risposta (chat {ChatId}, messaggio {MessageId})", job.ChatId, job.MessageId);
                }
                var milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                stats?.RecordJob(outcome, milliseconds);
                // l'ultima riga di ogni messaggio (dopo di lei il log lascia una riga vuota, vedi Logging.cs)
                logger.LogInformation("Lavoro concluso: chat={ChatId} id={MessageId} durata={Millis} ms", job.ChatId, job.MessageId, milliseconds);
            }
        }
        catch (OperationCanceledException)
        {
            // il server si sta spegnendo: i lavori ancora in coda si perdono (i messaggi sono già salvati)
        }
    }

    private async Task<JobOutcome> ProcessAsync(ReplyJob job, CancellationToken stopping)
    {
        await using var db = await dbFactory.CreateDbContextAsync(stopping);

        var chat = await db.Chats.AsNoTracking().SingleOrDefaultAsync(c => c.ChatId == job.ChatId, stopping); // cerco la chat a cui devo rispondere
        if (chat is null)
        {
            logger.LogWarning("Lavoro scartato: la chat {ChatId} non è più registrata", job.ChatId);
            return JobOutcome.Discarded;
        }

        var recent = await LoadRecentAsync(db, chat, stopping); // estraggo i messaggi recenti di quella chat 

        string answer;
        try
        {
            // il codice sceglie quali strumenti offrire guardando il messaggio a cui si risponde (l'ultimo)
            var now = DateTimeOffset.UtcNow;
            // una risposta breve a una domanda del bot ("sì", "quello della cena") porta con sé i segnali della domanda (stato della conversazione)
            var question = ToolSelector.QuestionBeingAnswered(recent);
            var selected = ToolSelector.Select(recent.Count > 0 ? recent[^1].Text : "", agent.Tools, question);
            logger.LogInformation("Strumenti offerti: chat={ChatId} strumenti={Tools}{AfterQuestion}", chat.ChatId,
                selected.Count == 0 ? "nessuno" : string.Join(",", selected.Select(t => $"{t.Tool.Name}({(t.Strong ? "forte" : "debole")})")),
                question is null ? "" : " (risposta a una domanda del bot)");

            // i promemoria in attesa si mostrano al modello solo se si parla di promemoria (e solo quelli di QUESTA chat)
            var reminders = selected.Any(t => t.Tool is CreateReminderTool or CancelReminderTool) ? await LoadPendingRemindersAsync(db, chat, stopping) : null;

            // per il secondo tentativo dopo una conferma falsa: istruzioni con le regole complete di TUTTI gli strumenti
            var retrySystem = prompts.Build(chat, recent, now, agent.Tools.Select(t => new SelectedTool(t, Strong: true)).ToList(), reminders)[0];
            var result = await agent.RunAsync(prompts.Build(chat, recent, now, selected, reminders), new ToolContext(chat, job.MessageId), stopping, selected.Select(t => t.Tool).ToList(), retrySystem); // il ciclo modello -> strumenti -> risposta
            answer = WhatsAppText.Clean(result.Text); // pulisco la risposta
        }
        catch (LlmException error)
        {
            // va in chat SOLO una frase di cortesia (mai il testo dell'errore) e non si salva: non è una vera risposta.
            // Se il modello ha mentito sull'azione di uno strumento, è la frase di quello strumento (dice cosa fare); altrimenti quella della chat
            logger.LogWarning("Il modello non ha risposto nella chat {ChatId}: {Message}", chat.ChatId, error.Message);
            await SendAsync(db, chat, job, error.UserMessage ?? chat.ErrorReply, stopping);
            return error.UserMessage is null ? JobOutcome.ModelError : JobOutcome.Courtesy; // con un messaggio dello strumento il modello ha risposto, ma mentendo
        }

        if (answer.Length == 0)
        {
            logger.LogWarning("Risposta vuota dopo la pulizia nella chat {ChatId}", chat.ChatId);
            await SendAsync(db, chat, job, chat.ErrorReply, stopping);
            return JobOutcome.Courtesy;
        }

        var (sent, replyTo) = await SendAsync(db, chat, job, answer, stopping);
        if (sent is null)
            return JobOutcome.NotSent; // il bridge non ha inviato: non si salva una risposta che nessuno ha ricevuto

        // si salva con l'id vero di WhatsApp (se il bridge non l'ha restituito, un id provvisorio)
        db.Messages.Add(new Message
        {
            MessageId = sent.MessageId ?? "bot-" + Guid.NewGuid().ToString("N"),
            ChatId = chat.ChatId,
            SenderId = null, // null = messaggio del bot
            Body = answer,
            ReplyToMessageId = sent.Quoted ? replyTo : null, // il messaggio citato, solo se la citazione è partita davvero
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            FromBot = true,
        });
        await db.SaveChangesAsync(stopping);
        logger.LogInformation("Risposta inviata: chat={ChatId} id={MessageId} lunghezza={Length} citata={Quoted}", chat.ChatId, sent.MessageId, answer.Length, sent.Quoted);
        return JobOutcome.Answered;
    }

    /// <summary>
    /// Invia al bridge decidendo ORA se citare il messaggio a cui si risponde (la regola sta in ReplyToAsync). Restituisce il messaggio inviato e il messaggio
    /// che si è chiesto di citare. Se l'invio non riesce lo scrive nel log e restituisce null (nessun ritentativo: chi ha scritto può ripetere).
    /// </summary>
    private async Task<(SentMessage? Sent, string? ReplyTo)> SendAsync(ErenDb db, Chat chat, ReplyJob job, string text, CancellationToken stopping)
    {
        var replyTo = await ReplyToAsync(db, chat, job, stopping);
        try
        {
            return (await bridge.SendAsync(chat.ChatId, text, replyTo, stopping), replyTo);
        }
        catch (BridgeException error)
        {
            logger.LogWarning("Risposta non inviata (chat {ChatId}): {Message}, codice {Status}", chat.ChatId, error.Message, error.StatusCode);
            return (null, replyTo);
        }
    }

    /// <summary>
    /// Quando citare (decide il CODICE, non il modello): nei gruppi la risposta cita sempre il messaggio che ha chiamato Eren, così si capisce a chi risponde;
    /// in privato solo se, nel frattempo, l'utente ha scritto altri messaggi (altrimenti un "ciao, come stai?" risposto subito non va citato).
    /// Restituisce l'id (di WhatsApp) del messaggio da citare, o null.
    /// </summary>
    private static async Task<string?> ReplyToAsync(ErenDb db, Chat chat, ReplyJob job, CancellationToken stopping)
    {
        // l'ordine di arrivo è l'Id interno del messaggio nel database
        var triggerId = await db.Messages
            .Where(m => m.ChatId == chat.ChatId && m.MessageId == job.MessageId)
            .Select(m => (long?)m.Id)
            .SingleOrDefaultAsync(stopping);
        if (triggerId is null)
            return null; // il messaggio non c'è più: niente da citare

        if (chat.Kind == "group")
            return job.MessageId;

        var newerFromUser = await db.Messages.AnyAsync(m => m.ChatId == chat.ChatId && !m.FromBot && m.Id > triggerId, stopping);
        return newerFromUser ? job.MessageId : null;
    }

    /// <summary>
    /// Gli ultimi messaggi DI QUESTA CHAT (anche le risposte del bot), dal più vecchio al più recente, con il nome di chi li ha scritti.
    /// Se un messaggio ne cita un altro, si aggiungono mittente e testo del messaggio citato (anche se è più vecchio dei messaggi recenti).
    /// </summary>
    /// <summary>I promemoria ancora da inviare di questa chat (mai di un'altra), dal più vicino: sono al massimo 20.</summary>
    private static Task<List<PendingReminder>> LoadPendingRemindersAsync(ErenDb db, Chat chat, CancellationToken stopping) =>
        db.Reminders.AsNoTracking()
            .Where(r => r.ChatId == chat.ChatId && r.Status == ReminderStatus.Pending)
            .OrderBy(r => r.EventAt).ThenBy(r => r.Id)
            .Select(r => new PendingReminder(r.Id, r.Text, r.EventAt, r.RemindAt))
            .ToListAsync(stopping);

    private static async Task<List<RecentMessage>> LoadRecentAsync(ErenDb db, Chat chat, CancellationToken stopping)
    {
        var rows = await db.Messages.AsNoTracking()
            .Where(m => m.ChatId == chat.ChatId) // sempre filtrato per chat: una chat non vede mai i messaggi di un'altra
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
            .Take(Prompts.MaxMessages)
            .Select(m => new
            {
                m.Body,
                m.FromBot,
                m.Timestamp,
                m.ReplyToMessageId,
                SenderName = db.Senders.Where(s => s.SenderId == m.SenderId).Select(s => s.Name).FirstOrDefault(),
            })
            .ToListAsync(stopping);
        rows.Reverse(); // dal più vecchio al più recente

        // i messaggi citati, tutti insieme in una sola domanda al database (sempre della stessa chat)
        var quotedIds = rows.Where(r => !r.FromBot && r.ReplyToMessageId != null).Select(r => r.ReplyToMessageId!).Distinct().ToList();
        var quoted = quotedIds.Count == 0
            ? []
            : await db.Messages.AsNoTracking()
                .Where(m => m.ChatId == chat.ChatId && quotedIds.Contains(m.MessageId))
                .Select(m => new
                {
                    m.MessageId,
                    m.Body,
                    m.FromBot,
                    SenderName = db.Senders.Where(s => s.SenderId == m.SenderId).Select(s => s.Name).FirstOrDefault(),
                })
                .ToDictionaryAsync(m => m.MessageId, stopping);

        string NameOf(bool fromBot, string? senderName) =>
            fromBot ? chat.BotName : string.IsNullOrWhiteSpace(senderName) ? "Utente" : senderName;

        return rows.Select(row =>
        {
            var original = row.ReplyToMessageId is not null && quoted.TryGetValue(row.ReplyToMessageId, out var found) ? found : null;
            return new RecentMessage(NameOf(row.FromBot, row.SenderName), row.Body, row.FromBot, row.Timestamp,
                original is null ? null : NameOf(original.FromBot, original.SenderName), original?.Body);
        }).ToList();
    }
}