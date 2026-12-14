// Test di ReminderService: invia i promemoria all'ora giusta, ritenta se il bridge è spento, rinuncia dopo 1 ora.
// Il tempo è FINTO (FakeClock): "tra 30 minuti" si prova in un istante. Database temporaneo, bridge finto.

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eren.Server.Tests;

public class ReminderServiceTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";
    private const string Private = "391111111111@s.whatsapp.net";

    // lunedì 14 dicembre 2026, 10:00 UTC = 11:00 a Roma (inverno: UTC+1)
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"eren-reminder-service-test-{Guid.NewGuid():N}.db");
    private readonly FakeBridgeHandler _bridge = new();
    private readonly ListLogger<ReminderService> _log = new();
    private ServiceProvider _services = null!;
    private IDbContextFactory<ErenDb> _dbFactory = null!;
    private BridgeClient _bridgeClient = null!;
    private ReminderService? _service;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={_databaseFile}")).BuildServiceProvider();
        _dbFactory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        await ErenDb.MigrateAsync(_dbFactory);
        await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [Group, Private] });
        _bridgeClient = new BridgeClient(new HttpClient(_bridge) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        if (_service is not null)
            await _service.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _databaseFile, _databaseFile + "-wal", _databaseFile + "-shm" })
            File.Delete(file);
    }

    private async Task StartAsync(IDbContextFactory<ErenDb>? factory = null)
    {
        _service = new ReminderService(factory ?? _dbFactory, _bridgeClient, _clock, _log);
        await _service.StartAsync(CancellationToken.None);
    }

    /// <summary>Un'ora relativa all'orologio finto, in secondi Unix.</summary>
    private long At(TimeSpan fromNow) => _clock.GetUtcNow().Add(fromNow).ToUnixTimeSeconds();

    private async Task<long> AddAsync(string chatId, string text, TimeSpan remindIn, TimeSpan? eventIn = null, string status = ReminderStatus.Pending)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var reminder = new Reminder { ChatId = chatId, Text = text, RemindAt = At(remindIn), EventAt = At(eventIn ?? remindIn), Status = status };
        db.Reminders.Add(reminder);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return reminder.Id;
    }

    private async Task<string> StatusOfAsync(long id)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        return (await db.Reminders.AsNoTracking().SingleAsync(r => r.Id == id, TestContext.Current.CancellationToken)).Status;
    }

    private Task WaitForSentAsync(int count) => Wait.UntilAsync(() => _bridge.Requests.Count >= count, $"{count} invii");
    private Task WaitForTimerAsync() => Wait.UntilAsync(() => _clock.PendingTimers > 0, "il servizio in attesa");

    // ---------- inviare all'ora giusta ----------

    [Fact]
    public async Task Un_promemoria_gia_scaduto_si_invia_subito_alla_sua_chat_e_si_segna_inviato()
    {
        var id = await AddAsync(Group, "Chiamata con Luca", remindIn: TimeSpan.FromMinutes(-5), eventIn: TimeSpan.FromMinutes(20));

        await StartAsync();
        await WaitForSentAsync(1);

        var request = Assert.Single(_bridge.Requests);
        Assert.Equal(Group, request.ChatId);
        Assert.Null(request.ReplyToMessageId); // i promemoria non citano
        await Wait.UntilAsync(async () => await StatusOfAsync(id) == ReminderStatus.Sent, "lo stato inviato");
    }

    [Fact]
    public async Task Un_promemoria_futuro_non_parte_prima_dell_ora_e_parte_quando_il_tempo_passa()
    {
        var id = await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(30));

        await StartAsync();
        await WaitForTimerAsync();
        _clock.Advance(TimeSpan.FromMinutes(29));
        await WaitForTimerAsync();                                        // il servizio si è risvegliato (aspetta al massimo 5 minuti), ha riletto e aspetta di nuovo
        Assert.Empty(_bridge.Requests);                                   // 29 minuti: ancora presto
        Assert.Equal(ReminderStatus.Pending, await StatusOfAsync(id));

        _clock.Advance(TimeSpan.FromMinutes(1));                          // 30 minuti: è l'ora
        await WaitForSentAsync(1);

        await Wait.UntilAsync(async () => await StatusOfAsync(id) == ReminderStatus.Sent, "lo stato inviato");
    }

    [Fact]
    public async Task Un_promemoria_nato_mentre_il_servizio_aspetta_parte_se_qualcuno_lo_sveglia()
    {
        await StartAsync();                                               // nessun promemoria: il servizio aspetta
        await WaitForTimerAsync();

        await AddAsync(Group, "Nuovo", remindIn: TimeSpan.Zero);
        _service!.Notify();                                               // come farà create_reminder dopo aver salvato

        await WaitForSentAsync(1);                                        // senza far passare il tempo
    }

    [Fact]
    public async Task Un_promemoria_annullato_mentre_si_aspetta_non_parte_mai()
    {
        var id = await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(30));
        await StartAsync();
        await WaitForTimerAsync();

        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            (await db.Reminders.SingleAsync(TestContext.Current.CancellationToken)).Status = ReminderStatus.Cancelled;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        _service!.Notify();                                               // come farà cancel_reminder
        _clock.Advance(TimeSpan.FromMinutes(31));

        await WaitForTimerAsync();                                        // il servizio ha riletto tutto e aspetta di nuovo
        Assert.Empty(_bridge.Requests);
        Assert.Equal(ReminderStatus.Cancelled, await StatusOfAsync(id));
    }

    [Fact]
    public async Task I_promemoria_partono_in_ordine_di_ora_d_avviso()
    {
        await AddAsync(Group, "secondo", remindIn: TimeSpan.FromMinutes(-3));
        await AddAsync(Group, "primo", remindIn: TimeSpan.FromMinutes(-5));
        await AddAsync(Group, "terzo", remindIn: TimeSpan.FromMinutes(-1));

        await StartAsync();
        await WaitForSentAsync(3);

        Assert.Equal(["primo", "secondo", "terzo"], _bridge.Requests.Select(r => r.Text.Split('\n')[0].Replace("⏰ Promemoria: ", "")));
    }

    [Fact]
    public async Task Ogni_promemoria_va_nella_sua_chat()
    {
        await AddAsync(Group, "del gruppo", remindIn: TimeSpan.FromMinutes(-2));
        await AddAsync(Private, "del privato", remindIn: TimeSpan.FromMinutes(-1));

        await StartAsync();
        await WaitForSentAsync(2);

        Assert.Equal([Group, Private], _bridge.Requests.Select(r => r.ChatId));
    }

    [Fact]
    public async Task Un_promemoria_gia_inviato_annullato_o_fallito_non_si_invia()
    {
        await AddAsync(Group, "a", TimeSpan.FromMinutes(-5), status: ReminderStatus.Sent);
        await AddAsync(Group, "b", TimeSpan.FromMinutes(-5), status: ReminderStatus.Cancelled);
        await AddAsync(Group, "c", TimeSpan.FromMinutes(-5), status: ReminderStatus.Failed);

        await StartAsync();
        await WaitForTimerAsync();

        Assert.Empty(_bridge.Requests);
    }

    // ---------- il messaggio ----------

    [Fact]
    public async Task Il_messaggio_inviato_si_salva_come_messaggio_del_bot_con_l_id_vero()
    {
        await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(-1), eventIn: TimeSpan.FromMinutes(30));

        await StartAsync();
        await WaitForSentAsync(1);

        await Wait.UntilAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
            return await db.Messages.AnyAsync(TestContext.Current.CancellationToken);
        }, "il messaggio salvato");
        await using var read = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var message = await read.Messages.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("3EB0FAKE1", Group, null, true, null), (message.MessageId, message.ChatId, message.SenderId, message.FromBot, message.ReplyToMessageId));
        Assert.Equal(_bridge.Requests.Single().Text, message.Body);
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), message.Timestamp);
    }

    [Theory]
    // (evento tra, testo atteso dopo la prima riga). Ora: lunedì 14 dicembre, 11:00 a Roma.
    [InlineData(20 * 60, "Oggi alle 11:20")]                       // più tardi oggi
    [InlineData(25 * 3600, "Domani alle 12:00")]                   // domani (martedì 15, 11:00 + 25 h = 12:00 di martedì)
    [InlineData(5 * 24 * 3600 + 8 * 3600, "Sabato 19 dicembre alle 19:00")] // un altro giorno: nome del giorno e data
    public async Task Il_messaggio_dice_quando_c_e_l_evento_in_ora_di_Roma(int eventInSeconds, string expectedLine)
    {
        await AddAsync(Group, "Cena da Luigi", remindIn: TimeSpan.FromMinutes(-1), eventIn: TimeSpan.FromSeconds(eventInSeconds));

        await StartAsync();
        await WaitForSentAsync(1);

        Assert.Equal($"⏰ Promemoria: Cena da Luigi\n{expectedLine}", _bridge.Requests.Single().Text);
    }

    [Fact]
    public async Task L_ora_dell_evento_segue_l_ora_legale()
    {
        // 10 luglio 2027, 18:00 UTC = 20:00 a Roma (estate: UTC+2)
        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Reminders.Add(new Reminder
            {
                ChatId = Group, Text = "Concerto", Status = ReminderStatus.Pending,
                RemindAt = At(TimeSpan.FromMinutes(-1)), EventAt = new DateTimeOffset(2027, 7, 10, 18, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await StartAsync();
        await WaitForSentAsync(1);

        Assert.Equal("⏰ Promemoria: Concerto\nSabato 10 luglio alle 20:00", _bridge.Requests.Single().Text);
    }

    [Fact]
    public async Task Se_l_evento_e_adesso_c_e_solo_il_testo_e_i_link_restano()
    {
        await AddAsync(Group, "Chiamata: https://meet.example/abc-def", remindIn: TimeSpan.Zero); // anticipo 0: avviso ed evento insieme

        await StartAsync();
        await WaitForSentAsync(1);

        Assert.Equal("⏰ Promemoria: Chiamata: https://meet.example/abc-def", _bridge.Requests.Single().Text);
    }

    // ---------- bridge spento: ritentativi ----------

    [Fact]
    public async Task Con_il_bridge_spento_il_promemoria_resta_in_attesa_e_si_riprova_dopo_30_secondi()
    {
        _bridge.Status = System.Net.HttpStatusCode.ServiceUnavailable;     // WhatsApp non connesso
        var id = await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(-1));

        await StartAsync();
        await WaitForSentAsync(1);                                         // primo tentativo: fallito
        await WaitForTimerAsync();
        Assert.Equal(ReminderStatus.Pending, await StatusOfAsync(id));

        _bridge.Status = System.Net.HttpStatusCode.OK;                     // il bridge torna
        _clock.Advance(ReminderService.RetryEvery);
        await WaitForSentAsync(2);

        await Wait.UntilAsync(async () => await StatusOfAsync(id) == ReminderStatus.Sent, "lo stato inviato");
    }

    [Fact]
    public async Task Dopo_un_ora_di_tentativi_falliti_il_promemoria_diventa_failed_e_non_si_riprova_piu()
    {
        _bridge.Status = System.Net.HttpStatusCode.ServiceUnavailable;
        var id = await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(-1));
        await StartAsync();
        await WaitForSentAsync(1);
        await WaitForTimerAsync();

        _clock.Advance(TimeSpan.FromMinutes(62));                          // è passata più di un'ora dall'ora d'avviso

        await Wait.UntilAsync(async () => await StatusOfAsync(id) == ReminderStatus.Failed, "lo stato failed");
        Assert.Single(_bridge.Requests);                                   // nessun altro tentativo
    }

    [Fact]
    public async Task Un_promemoria_scaduto_da_piu_di_un_ora_all_avvio_non_si_invia_ma_diventa_failed()
    {
        var id = await AddAsync(Group, "Troppo vecchio", remindIn: TimeSpan.FromHours(-2));

        await StartAsync();

        await Wait.UntilAsync(async () => await StatusOfAsync(id) == ReminderStatus.Failed, "lo stato failed");
        Assert.Empty(_bridge.Requests);
    }

    [Fact]
    public async Task Un_promemoria_scaduto_da_meno_di_un_ora_all_avvio_si_invia_ancora()
    {
        await AddAsync(Group, "Server spento un po'", remindIn: TimeSpan.FromMinutes(-50));

        await StartAsync();

        await WaitForSentAsync(1);
    }

    // ---------- robustezza ----------

    /// <summary>Un database che sbaglia le prime volte (per esempio occupato) e poi funziona.</summary>
    private sealed class FlakyDbFactory(IDbContextFactory<ErenDb> inner, int failures) : IDbContextFactory<ErenDb>
    {
        private int _remaining = failures;
        public ErenDb CreateDbContext() => _remaining-- > 0 ? throw new InvalidOperationException("database occupato (finto)") : inner.CreateDbContext();
    }

    [Fact]
    public async Task Un_errore_imprevisto_non_ferma_il_servizio_che_riprova_dopo_30_secondi()
    {
        await AddAsync(Group, "Cena", remindIn: TimeSpan.FromMinutes(-1));

        await StartAsync(new FlakyDbFactory(_dbFactory, failures: 1));
        await Wait.UntilAsync(() => _log.Lines.Any(l => l.Contains("Errore nel servizio dei promemoria")), "l'errore nel log");
        await WaitForTimerAsync();
        Assert.Empty(_bridge.Requests);

        _clock.Advance(ReminderService.RetryEvery);

        await WaitForSentAsync(1);
    }

    [Fact]
    public async Task Allo_spegnimento_il_servizio_si_ferma_subito_anche_se_sta_aspettando()
    {
        await AddAsync(Group, "Cena", remindIn: TimeSpan.FromHours(2));
        await StartAsync();
        await WaitForTimerAsync();

        var stopping = _service!.StopAsync(CancellationToken.None);

        Assert.True(await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)) == stopping, "lo spegnimento non è terminato");
    }

    [Fact]
    public async Task Nel_log_chat_e_id_del_promemoria_ma_mai_il_testo()
    {
        await AddAsync(Group, "TESTO-SEGRETO-DELLA-CENA", remindIn: TimeSpan.FromMinutes(-1));

        await StartAsync();
        await WaitForSentAsync(1);

        await Wait.UntilAsync(() => _log.Lines.Any(l => l.Contains("Promemoria inviato")), "la riga di log");
        Assert.Contains(_log.Lines, l => l.Contains("Promemoria inviato") && l.Contains(Group) && l.Contains("id="));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("SEGRETO"));
    }
}
