// Test del database dei promemoria (fase 5a): la tabella, i suoi vincoli, la cancellazione con la chat e il passaggio da un database vecchio
// (senza promemoria) a quello nuovo senza perdere dati. Il database è sempre TEMPORANEO.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Eren.Server.Tests;

public class RemindersDbTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";
    private const string OtherGroup = "120363000000000002@g.us";

    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"eren-reminders-test-{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;
    private IDbContextFactory<ErenDb> _dbFactory = null!;

    public ValueTask InitializeAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={_databaseFile}")).BuildServiceProvider();
        _dbFactory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _databaseFile, _databaseFile + "-wal", _databaseFile + "-shm" })
            File.Delete(file);
    }

    private async Task PrepareAsync(BotSettings? bot = null)
    {
        await ErenDb.MigrateAsync(_dbFactory);
        await ErenDb.SeedChatsAsync(_dbFactory, bot ?? new BotSettings { SeedChats = [Group, OtherGroup] });
    }

    private static Reminder NewReminder(string chatId, string text = "Cena da Luigi", long eventAt = 2_000_000_000, long remindAt = 2_000_000_000 - 1800, string status = ReminderStatus.Pending) =>
        new() { ChatId = chatId, Text = text, EventAt = eventAt, RemindAt = remindAt, Status = status };

    // ---------- l'anticipo predefinito di ogni chat ----------

    [Fact]
    public async Task Una_chat_nuova_riceve_l_anticipo_iniziale_dalle_impostazioni()
    {
        await PrepareAsync(new BotSettings { SeedChats = [Group], InitialReminderLeadMinutes = 45 });

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(45, (await db.Chats.SingleAsync(TestContext.Current.CancellationToken)).ReminderLeadMinutes);
    }

    [Fact]
    public void L_anticipo_iniziale_e_di_30_minuti_se_non_si_dice_altro()
    {
        Assert.Equal(30, new BotSettings().InitialReminderLeadMinutes);
    }

    [Fact]
    public async Task Zero_e_un_anticipo_valido_e_si_salva_davvero()
    {
        await PrepareAsync(new BotSettings { SeedChats = [Group], InitialReminderLeadMinutes = 0 });

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, (await db.Chats.SingleAsync(TestContext.Current.CancellationToken)).ReminderLeadMinutes); // non diventa 30: 0 significa "all'ora dell'evento"
    }

    [Fact]
    public async Task Cambiare_il_valore_iniziale_non_modifica_le_chat_gia_create()
    {
        await PrepareAsync(new BotSettings { SeedChats = [Group], InitialReminderLeadMinutes = 30 });
        await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [Group, OtherGroup], InitialReminderLeadMinutes = 90 });

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(30, (await db.Chats.SingleAsync(c => c.ChatId == Group, TestContext.Current.CancellationToken)).ReminderLeadMinutes);       // la vecchia resta com'era
        Assert.Equal(90, (await db.Chats.SingleAsync(c => c.ChatId == OtherGroup, TestContext.Current.CancellationToken)).ReminderLeadMinutes);  // la nuova ha il valore nuovo
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1441)]
    public void L_anticipo_iniziale_fuori_dai_limiti_e_una_configurazione_sbagliata(int minutes)
    {
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        var settings = new BotSettings { InitialReminderLeadMinutes = minutes };

        var valid = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(settings, new(settings), results, validateAllProperties: true);

        Assert.False(valid);
    }

    // ---------- la tabella ----------

    [Fact]
    public async Task Un_promemoria_si_salva_e_si_rilegge_uguale()
    {
        await PrepareAsync();
        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Reminders.Add(NewReminder(Group, "Chiamata: https://meet.example/abc", eventAt: 2_000_000_000, remindAt: 1_999_998_200));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var reminder = await read.Reminders.SingleAsync(TestContext.Current.CancellationToken);
        Assert.True(reminder.Id > 0);
        Assert.Equal((Group, "Chiamata: https://meet.example/abc", 2_000_000_000L, 1_999_998_200L, "pending"), (reminder.ChatId, reminder.Text, reminder.EventAt, reminder.RemindAt, reminder.Status));
    }

    [Fact]
    public async Task Si_puo_avvisare_proprio_all_ora_dell_evento()
    {
        await PrepareAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        db.Reminders.Add(NewReminder(Group, eventAt: 2_000_000_000, remindAt: 2_000_000_000)); // anticipo 0

        await db.SaveChangesAsync(TestContext.Current.CancellationToken); // non lancia
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("sent")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Gli_stati_ammessi_entrano(string status)
    {
        await PrepareAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        db.Reminders.Add(NewReminder(Group, status: status));

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData("done")]
    [InlineData("PENDING")]
    public async Task Uno_stato_inventato_non_entra_nel_database(string status)
    {
        await PrepareAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        db.Reminders.Add(NewReminder(Group, status: status));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Un_avviso_dopo_l_evento_non_entra_nel_database()
    {
        await PrepareAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        db.Reminders.Add(NewReminder(Group, eventAt: 2_000_000_000, remindAt: 2_000_000_001));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Un_promemoria_di_una_chat_non_registrata_non_entra()
    {
        await PrepareAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        db.Reminders.Add(NewReminder("120363999999999999@g.us"));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken)); // la chat deve esistere
    }

    [Fact]
    public async Task Ogni_chat_vede_solo_i_suoi_promemoria()
    {
        await PrepareAsync();
        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Reminders.AddRange(NewReminder(Group, "della prima"), NewReminder(OtherGroup, "della seconda"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var ofGroup = await read.Reminders.Where(r => r.ChatId == Group).Select(r => r.Text).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["della prima"], ofGroup);
    }

    [Fact]
    public async Task Togliendo_una_chat_si_cancellano_i_suoi_promemoria_ma_non_quelli_delle_altre()
    {
        await PrepareAsync();
        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Reminders.AddRange(NewReminder(Group, "della prima"), NewReminder(OtherGroup, "della seconda"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Chats.Remove(await db.Chats.SingleAsync(c => c.ChatId == Group, TestContext.Current.CancellationToken));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["della seconda"], await read.Reminders.Select(r => r.Text).ToListAsync(TestContext.Current.CancellationToken));
    }

    // ---------- il passaggio da un database vecchio (senza promemoria) ----------

    [Fact]
    public async Task Un_database_vecchio_si_aggiorna_senza_perdere_chat_e_messaggi_e_le_chat_ricevono_30_minuti()
    {
        // 1. un database "della fase 4": solo la prima migrazione, con una chat e un messaggio dentro
        await using (var old = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            var migrator = old.GetService<IMigrator>();
            await migrator.MigrateAsync("20261207211319_Initial", TestContext.Current.CancellationToken);
            await old.Database.ExecuteSqlRawAsync(
                "INSERT INTO chats (ChatId, Kind, ReplyMode, BotName, SystemPrompt, ErrorReply) VALUES ('120363000000000001@g.us', 'group', 'name', 'Eren', 'prompt', 'errore')", TestContext.Current.CancellationToken);
            await old.Database.ExecuteSqlRawAsync(
                "INSERT INTO messages (MessageId, ChatId, Body, Timestamp, FromBot) VALUES ('m1', '120363000000000001@g.us', 'ciao', 1780000000, 0)", TestContext.Current.CancellationToken);
        }

        // 2. l'avvio del server nuovo: applica le migrazioni mancanti
        await ErenDb.MigrateAsync(_dbFactory);

        // 3. i dati ci sono ancora e la chat ha l'anticipo iniziale
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var chat = await db.Chats.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("Eren", 30), (chat.BotName, chat.ReminderLeadMinutes));
        Assert.Equal("ciao", (await db.Messages.SingleAsync(TestContext.Current.CancellationToken)).Body);
        Assert.Empty(await db.Reminders.ToListAsync(TestContext.Current.CancellationToken));
    }
}
