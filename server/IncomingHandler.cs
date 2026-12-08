// Il percorso di un messaggio: comandi, chat registrata, salvataggio, decisione se rispondere, contesto, risposta.

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Eren.Server;

public sealed class IncomingHandler(IDbContextFactory<ErenDb> dbFactory, ILlm llm, Prompts prompts, ILogger<IncomingHandler> logger)
{
    // codice di SQLite per "esiste già una riga con questa chiave unica" (il doppione di chat + id messaggio)
    private const int SqliteUniqueViolation = 2067;

    /// <summary>
    ///  Riceve un messaggio dal bridge e decide la risposta (BotReply senza testo = il bot tace)
    /// </summary>
    public async Task<BotReply> HandleAsync(IncomingMessage message)
    {
        // il bridge è fidato, ma il JSON è comuqnue dato in ingresso: un messaggio senza d validi non lo si elabora
        var kind = ChatIds.Kind(message.ChatId);

        if (kind is null || string.IsNullOrEmpty(message.MessageId) || string.IsNullOrEmpty(message.SenderId))
        {
            logger.LogWarning("Messaggio scartato: chat_id, message_id o sender_id non validi");
            return new BotReply();
        }

        var text = (message.Text ?? "").Trim();
        var command = text.ToLowerInvariant();

        //a) !ping e !id funzionano in qualsiasi gruppo, servono a scoprire l'id del gruppo nuovo
        //Nelle chat private anche faccio funzioanre l'id
        if (command == "!ping")
        {
            logger.LogInformation("!ping nella chat {ChatId}", message.ChatId);
            return new BotReply("pong 🏓");
        }
        if (command == "!id")
        {
            logger.LogInformation("!id nella chat {ChatId}", message.ChatId);
            return new BotReply(message.ChatId);
        }

        //b) chat non registrata: silenzio, niente creato e niente salvato
        await using var db = await dbFactory.CreateDbContextAsync();


        var chat = await db.Chats.AsNoTracking().SingleOrDefaultAsync(c => c.ChatId == message.ChatId);

        if (chat is null)
        {
            logger.LogInformation("Messaggio ignorato: chat non registrata ({ChatId})", message.ChatId);
            return new BotReply();
        }

        // c) chat regostrata: il messaggio si salva. Se era già salvato il bridge lo ha consegnato 2 volte
        if (!await SaveMessageAsync(db, message))
        {
            logger.LogInformation("Messaggio doppio ignorato: chat={ChatId} id={MessageId}", message.ChatId, message.MessageId);
            return new BotReply();
        }

        // se il salvataggio va abuon fine figo 
        logger.LogInformation("Messaggio salvato: chat={ChatId} id={MessageId} lunghezza={Length}", message.ChatId, message.MessageId, text.Length);

        // d) aiuto
        if (command is "!help" or "!aiuto")
            return await ReplyAsync(db, chat, BuildHelpText(chat));

        // e) altri messaggi: in privato risponde sempre il bot, nei gruppi solo se chiamato per nome (gli altri messaggi vengono salvati come contesto)
        if (chat.ReplyMode == "name" && !IsCalled(text, chat.BotName))
        {
            return new BotReply();
        }

        return await AnswerAsync(db, chat);



    }


    /// <summary>Vero se il testo contiene il nome del bot come parola intera: "Eren, ..." sì, "Erenne" e "Karen" no (maiuscole ignorate).</summary>
    private static bool IsCalled(string text, string botName) => Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(botName)}(?![\p{{L}}\p{{N}}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); // regex necessaria

    /// <summary>
    /// Costruisce il prompt con i messaggi recenti, chiede la risposta al modello, la pulisce per WhatsApp e la salva.
    /// Se il modello non risponde va in chat SOLO la frase di cortesia della chat (mai il testo dell'errore) e non si salva.
    /// </summary>
    private async Task<BotReply> AnswerAsync(ErenDb db, Chat chat)
    {
        var recent = await LoadRecentAsync(db, chat);

        string answer;

        // quindi devo rispondere chiamo la completition sul modello
        try
        {
            var reply = await llm.CompleteAsync(prompts.Build(chat, recent, DateTimeOffset.UtcNow), thinking: false);
            answer = WhatsAppText.Clean(reply.Text);
        }
        catch (LlmException error)
        {
            logger.LogWarning("Il modello non ha risposto nella chat {ChatId}: {Message}", chat.ChatId, error.Message);
            return new BotReply(chat.ErrorReply);
        }

        if (answer.Length == 0)
        {
            logger.LogWarning("Risposta vuota dopo la pulizia nella chat {ChatId}", chat.ChatId);
            return new BotReply(chat.ErrorReply);
        }

        logger.LogInformation("Risposta pronta per la chat {ChatId}: lunghezza={Length}", chat.ChatId, answer.Length);
        return await ReplyAsync(db, chat, answer);


    }


    /// <summary>Gli ultimi messaggi DI QUESTA CHAT (anche le risposte del bot), dal più vecchio al più recente, con il nome di chi li ha scritti.</summary>
    private static async Task<List<RecentMessage>> LoadRecentAsync(ErenDb db, Chat chat)
    {
        // vado a prendere le rows nel db ci costruisco una lista di recentMessage
        var rows = await db.Messages.AsNoTracking()
           .Where(m => m.ChatId == chat.ChatId) // sempre filtrato per chat: una chat non vede mai i messaggi di un'altra
           .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
           .Take(Prompts.MaxMessages)
           .Select(m => new
           {
               m.Body,
               m.FromBot,
               m.Timestamp,
               SenderName = db.Senders.Where(s => s.SenderId == m.SenderId).Select(s => s.Name).FirstOrDefault(),
           })
           .ToListAsync();
        rows.Reverse(); // dal più vecchio al più recente

        return rows.Select(row => new RecentMessage(
            row.FromBot ? chat.BotName : string.IsNullOrWhiteSpace(row.SenderName) ? "Utente" : row.SenderName,
            row.Body, row.FromBot, row.Timestamp)).ToList();
    }



    ///<summary> Salva il mittente (se nuovo col nome cambiato) e il messaggio. se torna FAlse il messaggio era già salvato
    private static async Task<bool> SaveMessageAsync(ErenDb db, IncomingMessage message)
    {
        // mi faccio ritornare il sender, cos' lo salvo se non presente
        var sender = await db.Senders.FindAsync(message.SenderId);

        if (sender is null)
        {
            db.Senders.Add(new Sender { SenderId = message.SenderId, Name = message.SenderName ?? "" });
        }
        else if (!string.IsNullOrEmpty(message.SenderName) && sender.Name != message.SenderName) // nome cambiato
        {
            sender.Name = message.SenderName; // il nome può cambiare, l'id no
        }

        // aggiunto al messaggio
        db.Messages.Add(new Message
        {
            MessageId = message.MessageId,
            ChatId = message.ChatId,
            SenderId = message.SenderId,
            Body = message.Text ?? "",
            ReplyToMessageId = string.IsNullOrEmpty(message.ReplyToMessageId) ? null : message.ReplyToMessageId,
            Timestamp = message.Timestamp,
        });

        // provo a salvare le cose database
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteUniqueViolation })
        {
            return false;
        }

    }


    /// <summary>Salva la risposta del bot (segnata come del bot) e la restituisce al bridge.</summary>
    private static async Task<BotReply> ReplyAsync(ErenDb db, Chat chat, string text)
    {
        db.Messages.Add(new Message
        {
            MessageId = "bot-" + Guid.NewGuid().ToString("N"), // id provvisorio: con la fase 3 sarà quello vero di WhatsApp
            ChatId = chat.ChatId,
            SenderId = null, // null = messaggio del bot
            Body = text,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            FromBot = true,
        });

        await db.SaveChangesAsync();
        return new BotReply(text);

    }

    /// <summary>L'elenco dei comandi (formato semplice, adatto a WhatsApp). !ping e !id esistono solo nei gruppi.</summary>
    /// TODO decidere se levarlo o meno in generale non ci sono molte cose o capire cosa aggiujngere qua
    private static string BuildHelpText(Chat chat)
    {
        var howToAsk = chat.ReplyMode == "name"
            ? $"- scrivi *{chat.BotName}* nel messaggio per fare una domanda al bot"
            : "- scrivi un messaggio qualsiasi: il bot risponde";
        var serviceCommands = "- !ping: controlla che il bot sia attivo\n- !id: mostra l'ID di questa chat\n";
        return $"*{chat.BotName}* - comandi disponibili:\n{serviceCommands}- !help: mostra questo elenco\n{howToAsk}";
    }

}
