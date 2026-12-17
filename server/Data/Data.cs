// Il database: le entità (Chat, Sender, Message) e il DbContext EF Core che le collega alle tabelle di SQLite.
// Date in secondi Unix UTC, nessun campo di servizio (created_at...). Ogni lettura di dati di una chat richiede il chat_id.
// I promemoria arrivano nella fase 5, gli allegati nella fase 9: ogni novità è una migrazione, il database non si cancella mai.

using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

/// <summary>Una chat in cui il bot è attivo, con le sue impostazioni. Una chat senza riga è ignorata.</summary>
public sealed class Chat
{
    public required string ChatId { get; set; }      // es. 1203...@g.us oppure 39333...@s.whatsapp.net
    public required string Kind { get; set; }        // "group" | "private"
    public string? Name { get; set; }                // facoltativo: lo scrive l'admin
    public required string ReplyMode { get; set; }   // "name" (risponde se chiamato per nome) | "always"
    public required string BotName { get; set; }     // nome con cui il bot si presenta e con cui lo si chiama
    public required string SystemPrompt { get; set; }// istruzioni di questa chat (data e ora le aggiunge il codice)
    public required string ErrorReply { get; set; }  // frase mostrata quando il modello non risponde
    public required int ReminderLeadMinutes { get; set; } // anticipo predefinito dei promemoria di questa chat, in minuti (0 = all'ora dell'evento)
}

/// <summary>Chi scrive nelle chat: l'id non cambia mai, il nome può cambiare.</summary>
public sealed class Sender
{
    public required string SenderId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>Un messaggio di una chat (anche le risposte del bot, con FromBot = true).</summary>
public sealed class Message
{
    public long Id { get; set; }                      // chiave interna
    public required string MessageId { get; set; }    // id assegnato da WhatsApp
    public required string ChatId { get; set; }
    public string? SenderId { get; set; }             // null = messaggio del bot
    public string Body { get; set; } = "";
    public string? ReplyToMessageId { get; set; }     // NON è una chiave esterna: il messaggio citato può non essere salvato
    public long Timestamp { get; set; }               // secondi Unix (UTC)
    public bool FromBot { get; set; }
}

/// <summary>
/// Un'impostazione globale modificabile dalla dashboard (chiave e valore, entrambi testo). Se c'è, vince sul valore di appsettings.json:
/// vedi SettingsStore. Per esempio i valori iniziali delle chat nuove, le istruzioni generali, il modello, il tema.
/// </summary>
public sealed class Setting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}

/// <summary>Gli stati di un promemoria: un valore fuori da questi non entra nel database (c'è anche un vincolo nella tabella).</summary>
public static class ReminderStatus
{
    public const string Pending = "pending"; // da inviare
    public const string Sent= "sent";        // inviato
    public const string Failed = "failed";   // non si è riuscito a inviarlo entro il tempo massimo
    public const string Cancelled = "cancelled"; // annullato da chi era nella chat
}

/// <summary>
/// Un promemoria di una chat. Due orari: quando c'è l'evento (EventAt) e quando avvisare (RemindAt, di solito un po' prima).
/// Date in secondi Unix UTC, come i messaggi. Il database è la fonte di verità: le sveglie non si tengono in memoria.
/// </summary>
public sealed class Reminder
{
    public long Id {get; set;}                // chiave interna
    public required string ChatId {get; set;} //l'id della chat a cui appartiene e in cui si invia
    public required string Text {get; set;}   // cosa ricordare con eventuali link 
    public long EventAt {get; set;}           // Quando c'è l'evento 
    public long RemindAt {get; set; }         //Quando inviare l'avviso 
    public required string Status{ get; set;} // è il reminder dello status 
}


public sealed class ErenDb(DbContextOptions<ErenDb> options) : DbContext(options)
{
    public DbSet<Chat> Chats => Set<Chat>();
    public DbSet<Sender> Senders => Set<Sender>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<Setting> Settings => Set<Setting>();

    // creazione delle entità
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Chat>(chat =>
        {
            chat.ToTable("chats", table =>
            {
                table.HasCheckConstraint("CK_chats_kind", "\"Kind\" IN ('group', 'private')");
                table.HasCheckConstraint("CK_chats_reply_mode", "\"ReplyMode\" IN ('name', 'always')");
                // un chat_id che non finisce con uno di questi suffissi non è valido (stessa regola di ChatIds.Kind)
                table.HasCheckConstraint("CK_chats_chat_id",
                    "\"ChatId\" LIKE '_%@g.us' OR \"ChatId\" LIKE '_%@s.whatsapp.net' OR \"ChatId\" LIKE '_%@lid'");
            });
            chat.HasKey(x => x.ChatId);
        });

        model.Entity<Reminder>(reminder =>
        {
           reminder.ToTable("reminders", table =>
            {
                table.HasCheckConstraint("CK_reminders_status", "\"Status\" IN ('pending', 'sent', 'failed', 'cancelled')");
                table.HasCheckConstraint("CK_reminders_times", "\"RemindAt\" <= \"EventAt\""); // l'avviso non può arrivare dopo l'evento
            });
            reminder.HasIndex(x => new { x.Status, x.RemindAt }); // per trovare il prossimo da inviare
            reminder.HasIndex(x => new { x.ChatId, x.Status });   // per elencare quelli in attesa di una chat
            // Cascade: togliere una chat cancella anche i suoi promemoria (a differenza dei messaggi, che restano)
            reminder.HasOne<Chat>().WithMany().HasForeignKey(x => x.ChatId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<Setting>(setting =>
        {
            setting.ToTable("settings");
            setting.HasKey(x => x.Key);
        });

        model.Entity<Sender>(sender =>
        {
            sender.ToTable("senders");
            sender.HasKey(x => x.SenderId);
        });

        model.Entity<Message>(message =>
        {
            message.ToTable("messages");
            message.HasIndex(x => new { x.ChatId, x.MessageId }).IsUnique();  // lo stesso messaggio non si salva due volte
            message.HasIndex(x => new { x.ChatId, x.Timestamp });             // per leggere gli ultimi messaggi di una chat
            // Niente chiave esterna verso la chat: togliere una chat dalla dashboard può TENERE i suoi messaggi (se la riaggiungi, riappaiono).
            // Cancellarli è una scelta esplicita di chi toglie la chat (ChatAdmin.RemoveAsync).
            // Restrict verso il mittente: togliere un mittente NON cancella i messaggi in automatico
            message.HasOne<Sender>().WithMany().HasForeignKey(x => x.SenderId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>All'avvio: crea il database se manca e applica le migrazioni mancanti (aggiunge, non cancella mai dati).</summary>
    public static async Task MigrateAsync(IDbContextFactory<ErenDb> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;"); // letture e scritture insieme senza bloccarsi
    }




    /// <summary>
    /// All'avvio: se il database NON ha ancora nessuna chat (primo avvio), crea quelle di Bot:SeedChats con i valori iniziali (quelli della dashboard,
    /// se ci sono, altrimenti quelli di appsettings). Se c'è già almeno una chat non fa niente: da lì in poi le chat si gestiscono dalla dashboard,
    /// e una chat rimossa lì non deve rinascere al riavvio solo perché è ancora scritta nel file. Restituisce quante ne ha create.
    /// </summary>
    public static async Task<int> SeedChatsAsync(IDbContextFactory<ErenDb> factory, BotSettings bot, SettingsStore? settings = null)
    {

        if (bot.SeedChats.Length == 0)
        {
            return 0;
        }

        await using var db = await factory.CreateDbContextAsync();
        if (await db.Chats.AnyAsync())
            return 0; // il database ha già delle chat: l'elenco del file non serve più (e non deve far rinascere quelle rimosse dalla dashboard)

        // i valori iniziali: dalla dashboard (tabella settings) se ci sono, altrimenti da appsettings (e dal file del prompt)
        var initial = (settings ?? new SettingsStore(factory)).Initial(bot);
        var created = 0;

        // per ogni chat ci sparo i prompts
        foreach (var chatId in bot.SeedChats.Distinct())
        {
            var kind = ChatIds.Kind(chatId)!; // già validato all'avvio (BotSettings)

            db.Chats.Add(new Chat
            {
                ChatId = chatId,
                Kind = kind,
                ReplyMode = kind == "group" ? "name" : "always", // gruppi: solo se chiamato; privati: sempre
                BotName = initial.BotName,
                SystemPrompt = initial.Prompt,
                ErrorReply = initial.ErrorReply,
                ReminderLeadMinutes = initial.ReminderLeadMinutes,
            });
            created++;
        }

        await db.SaveChangesAsync();
        return created; // ritorno il numero delle chat create

    }


}