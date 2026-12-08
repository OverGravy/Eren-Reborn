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

public sealed class ErenDb(DbContextOptions<ErenDb> options) : DbContext(options)
{
    public DbSet<Chat> Chats => Set<Chat>();
    public DbSet<Sender> Senders => Set<Sender>();
    public DbSet<Message> Messages => Set<Message>();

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
            // Restrict = togliere una chat o un mittente NON cancella i messaggi in automatico
            message.HasOne<Chat>().WithMany().HasForeignKey(x => x.ChatId).OnDelete(DeleteBehavior.Restrict);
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
    /// All'avvio: crea le chat di Bot:SeedChats che non sono ancora in tabella, con i valori iniziali (finché non c'è la dashboard).
    /// Una chat già presente non si tocca mai. Restituisce quante ne ha create.
    /// </summary>
    public static async Task<int> SeedChatsAsync(IDbContextFactory<ErenDb> factory, BotSettings bot)
    {

        if (bot.SeedChats.Length == 0)
        {
            return 0;
        }

        // dove sta il file dei prompt
        var promptFile = Path.GetFullPath(bot.InitialPromptFile, ProjectPaths.Root);

        // legge il file e lo infila dentro prompt
        var prompt = (await File.ReadAllTextAsync(promptFile)).Trim();

        await using var db = await factory.CreateDbContextAsync();
        var created = 0;

        // per ogni chat ci sparo i prompts
        foreach (var chatId in bot.SeedChats.Distinct())
        {
            if (await db.Chats.AnyAsync(chat => chat.ChatId == chatId))
                continue; // già registrata: le sue impostazioni non cambiano

            var kind = ChatIds.Kind(chatId)!; // già validato all'avvio (BotSettings)

            db.Chats.Add(new Chat
            {
                ChatId = chatId,
                Kind = kind,
                ReplyMode = kind == "group" ? "name" : "always", // gruppi: solo se chiamato; privati: sempre
                BotName = bot.InitialBotName,
                SystemPrompt = prompt,
                ErrorReply = bot.InitialErrorReply,
            });
            created++;
        }

        await db.SaveChangesAsync();
        return created; // ritorno il numero delle chat create

    }


}