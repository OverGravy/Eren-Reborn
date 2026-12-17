// Le operazioni della dashboard sulle chat: elenco con i numeri, aggiungere, modificare e rimuovere.
// Le regole dei dati stanno QUI (non nelle pagine): così si provano con i test e valgono per qualunque chi le chiami.

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Eren.Server;

/// <summary>L'esito di un'operazione della dashboard: riuscita o no, con il testo da mostrare (il motivo dell'errore, o cosa è successo).</summary>
public sealed record AdminResult(bool Ok, string Message)
{
    public static AdminResult Success(string message) => new(true, message);
    public static AdminResult Fail(string message) => new(false, message);
}

/// <summary>Una riga della tabella delle chat: la chat e qualche numero.</summary>
public sealed record ChatRow(Chat Chat, int Messages, long? LastMessageAt, int PendingReminders);

/// <summary>Le impostazioni di una chat che si possono modificare dalla dashboard (il chat_id e il tipo no).</summary>
public sealed record ChatEdit(string ChatId, string? Name, string ReplyMode, string BotName, string SystemPrompt, string ErrorReply, int ReminderLeadMinutes);

public sealed class ChatAdmin(IDbContextFactory<ErenDb> dbFactory, SettingsStore settings, IOptions<BotSettings> bot, AvatarService avatars, SeenChats seenChats, ILogger<ChatAdmin> logger)
{
    // i limiti dei campi (la pagina li mostra, il codice li fa rispettare)
    public const int MaxName = 80;
    public const int MaxBotName = 40;
    public const int MaxErrorReply = 300;
    public const int MaxPrompt = 8000;
    public const int MaxLeadMinutes = 1440;

    /// <summary>Tutte le chat registrate con messaggi, ultima attività e promemoria in attesa. Prima quelle con attività più recente.</summary>
    public async Task<List<ChatRow>> ListAsync(CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var chats = await db.Chats.AsNoTracking().ToListAsync(cancellation);
        var messages = await db.Messages.AsNoTracking().GroupBy(m => m.ChatId)
            .Select(g => new { ChatId = g.Key, Count = g.Count(), Last = g.Max(m => m.Timestamp) }).ToDictionaryAsync(g => g.ChatId, cancellation);
        var pending = await db.Reminders.AsNoTracking().Where(r => r.Status == ReminderStatus.Pending).GroupBy(r => r.ChatId)
            .Select(g => new { ChatId = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.ChatId, g => g.Count, cancellation);

        return chats
            .Select(chat => new ChatRow(chat,
                messages.TryGetValue(chat.ChatId, out var m) ? m.Count : 0,
                messages.TryGetValue(chat.ChatId, out var last) ? last.Last : null,
                pending.GetValueOrDefault(chat.ChatId)))
            .OrderByDescending(row => row.LastMessageAt ?? 0).ThenBy(row => row.Chat.Name ?? row.Chat.ChatId)
            .ToList();
    }

    public async Task<Chat?> GetAsync(string chatId, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        return await db.Chats.AsNoTracking().SingleOrDefaultAsync(c => c.ChatId == chatId, cancellation);
    }

    /// <summary>Registra una chat con i valori iniziali (quelli della dashboard, o di appsettings). Da quel momento il bot lavora lì, senza riavvii.</summary>
    public async Task<AdminResult> AddAsync(string chatId, string? name, CancellationToken cancellation = default)
    {
        chatId = (chatId ?? "").Trim();
        var kind = ChatIds.Kind(chatId);
        if (kind is null)
            return AdminResult.Fail("L'id non è valido: deve finire con @g.us (gruppo), @s.whatsapp.net o @lid (contatto). Lo trovi scrivendo !id nella chat.");
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is { Length: > MaxName })
            return AdminResult.Fail($"Il nome è troppo lungo (massimo {MaxName} caratteri).");

        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        if (await db.Chats.AnyAsync(c => c.ChatId == chatId, cancellation))
            return AdminResult.Fail("Questa chat è già registrata.");

        var initial = settings.Initial(bot.Value);
        db.Chats.Add(new Chat
        {
            ChatId = chatId,
            Kind = kind,
            Name = name,
            ReplyMode = kind == "group" ? "name" : "always", // gruppi: solo se chiamato per nome; privati: sempre
            BotName = initial.BotName,
            SystemPrompt = initial.Prompt,
            ErrorReply = initial.ErrorReply,
            ReminderLeadMinutes = initial.ReminderLeadMinutes,
        });
        await db.SaveChangesAsync(cancellation);
        seenChats.Forget(chatId);
        logger.LogInformation("Chat registrata dalla dashboard: chat={ChatId} tipo={Kind}", chatId, kind);
        return AdminResult.Success(kind == "group" ? "Gruppo registrato: Eren risponde quando lo chiamano per nome." : "Contatto registrato: Eren risponde sempre.");
    }

    /// <summary>I controlli sui campi di una chat; null se vanno bene, altrimenti il primo problema.</summary>
    public static string? Validate(ChatEdit edit)
    {
        if (edit.Name is { Length: > MaxName })
            return $"Il nome è troppo lungo (massimo {MaxName} caratteri).";
        if (edit.ReplyMode is not ("name" or "always"))
            return "La modalità di risposta deve essere «per nome» o «sempre».";
        if (string.IsNullOrWhiteSpace(edit.BotName) || edit.BotName.Trim().Length > MaxBotName || edit.BotName.Contains('\n'))
            return $"Il nome del bot è obbligatorio, su una riga, al massimo {MaxBotName} caratteri.";
        if (string.IsNullOrWhiteSpace(edit.ErrorReply) || edit.ErrorReply.Trim().Length > MaxErrorReply)
            return $"La frase d'errore è obbligatoria, al massimo {MaxErrorReply} caratteri.";
        if (string.IsNullOrWhiteSpace(edit.SystemPrompt) || edit.SystemPrompt.Trim().Length > MaxPrompt)
            return $"Il prompt della chat è obbligatorio, al massimo {MaxPrompt} caratteri.";
        if (edit.ReminderLeadMinutes is < 0 or > MaxLeadMinutes)
            return $"L'anticipo dei promemoria deve essere tra 0 e {MaxLeadMinutes} minuti.";
        return null;
    }

    /// <summary>Salva le impostazioni della chat. Valgono dal messaggio successivo (il lavoratore rilegge la chat a ogni risposta).</summary>
    public async Task<AdminResult> UpdateAsync(ChatEdit edit, CancellationToken cancellation = default)
    {
        if (Validate(edit) is { } problem)
            return AdminResult.Fail(problem);

        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var chat = await db.Chats.SingleOrDefaultAsync(c => c.ChatId == edit.ChatId, cancellation);
        if (chat is null)
            return AdminResult.Fail("Questa chat non è più registrata.");

        chat.Name = string.IsNullOrWhiteSpace(edit.Name) ? null : edit.Name.Trim();
        chat.ReplyMode = edit.ReplyMode;
        chat.BotName = edit.BotName.Trim();
        chat.SystemPrompt = edit.SystemPrompt.Trim();
        chat.ErrorReply = edit.ErrorReply.Trim();
        chat.ReminderLeadMinutes = edit.ReminderLeadMinutes;
        await db.SaveChangesAsync(cancellation);
        logger.LogInformation("Impostazioni della chat modificate dalla dashboard: chat={ChatId}", edit.ChatId);
        return AdminResult.Success("Impostazioni salvate: valgono dal prossimo messaggio.");
    }

    /// <summary>
    /// Toglie la chat: smette di rispondere lì e i suoi promemoria si cancellano con lei. I MESSAGGI restano, a meno che chi toglie la chat
    /// non chieda esplicitamente di cancellarli (se la riaggiungi, la storia riappare).
    /// </summary>
    public async Task<AdminResult> RemoveAsync(string chatId, bool deleteMessages, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var chat = await db.Chats.SingleOrDefaultAsync(c => c.ChatId == chatId, cancellation);
        if (chat is null)
            return AdminResult.Fail("Questa chat non è più registrata.");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        var reminders = await db.Reminders.CountAsync(r => r.ChatId == chatId, cancellation);
        var messages = await db.Messages.CountAsync(m => m.ChatId == chatId, cancellation);
        if (deleteMessages)
            await db.Messages.Where(m => m.ChatId == chatId).ExecuteDeleteAsync(cancellation);
        db.Chats.Remove(chat); // i promemoria si cancellano da soli (cascata nel database)
        await db.SaveChangesAsync(cancellation);
        await transaction.CommitAsync(cancellation);

        avatars.Forget(chatId);
        logger.LogInformation("Chat rimossa dalla dashboard: chat={ChatId} promemoria={Reminders} messaggi={Messages} cancellati={Deleted}", chatId, reminders, messages, deleteMessages);
        return AdminResult.Success(deleteMessages
            ? $"Chat rimossa: cancellati {reminders} promemoria e {messages} messaggi."
            : $"Chat rimossa: cancellati {reminders} promemoria, i {messages} messaggi restano nel database.");
    }
}
