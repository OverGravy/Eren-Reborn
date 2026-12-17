// Test di ciò che la dashboard sa solo mentre il backend gira (fase 6): i contatori dall'avvio, le chat viste di recente, il semaforo dei lavori,
// la console (righe del backend in memoria e righe del bridge lette dal suo file), le foto profilo e il cambio del modello.

using System.Threading.Channels;
using Eren.Server.Dashboard;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;

namespace Eren.Server.Tests;

public class RuntimeStatsTests
{
    [Fact]
    public void I_contatori_partono_da_zero()
    {
        var snapshot = new RuntimeStats().Snapshot();

        Assert.Equal((0, 0.0, 0L, 0, 0, 0), (snapshot.Answers, snapshot.AverageMs, snapshot.MaxMs, snapshot.Courtesy, snapshot.ModelErrors, snapshot.NotSent));
        Assert.Empty(snapshot.Tools);
    }

    [Fact]
    public void Solo_le_risposte_date_entrano_nella_media_e_nel_massimo()
    {
        var stats = new RuntimeStats();

        stats.RecordJob(JobOutcome.Answered, 1000);
        stats.RecordJob(JobOutcome.Answered, 3000);
        stats.RecordJob(JobOutcome.Courtesy, 99_999);   // la frase di cortesia non ha aspettato il modello
        stats.RecordJob(JobOutcome.Discarded, 99_999);

        var snapshot = stats.Snapshot();
        Assert.Equal((2, 2000.0, 3000L), (snapshot.Answers, snapshot.AverageMs, snapshot.MaxMs));
        Assert.Equal(1, snapshot.Courtesy);
    }

    [Fact]
    public void Un_errore_del_modello_conta_anche_come_frase_di_cortesia_e_un_invio_fallito_a_parte()
    {
        var stats = new RuntimeStats();

        stats.RecordJob(JobOutcome.ModelError, 10);
        stats.RecordJob(JobOutcome.NotSent, 10);

        var snapshot = stats.Snapshot();
        Assert.Equal((1, 1, 1, 0), (snapshot.ModelErrors, snapshot.Courtesy, snapshot.NotSent, snapshot.Answers));
    }

    [Fact]
    public void Gli_strumenti_si_contano_con_gli_errori_e_i_tentativi_a_parte()
    {
        var stats = new RuntimeStats();

        stats.RecordToolRun("create_reminder", isError: false);
        stats.RecordToolRun("create_reminder", isError: true);
        stats.RecordToolRun("summarize_chat", isError: false);
        stats.RecordSecondAttempt();
        stats.RecordSecondAttempt();
        stats.RecordFalseConfirmation();

        var snapshot = stats.Snapshot();
        Assert.Equal(new ToolCount(2, 1), snapshot.Tools["create_reminder"]);
        Assert.Equal(new ToolCount(1, 0), snapshot.Tools["summarize_chat"]);
        Assert.Equal((2, 1), (snapshot.SecondAttempts, snapshot.FalseConfirmations));
    }

    [Fact]
    public async Task Contare_da_molti_thread_non_perde_niente()
    {
        var stats = new RuntimeStats();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
                stats.RecordToolRun("x", isError: false);
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(4000, stats.Snapshot().Tools["x"].Runs);
    }
}

public class SeenChatsTests
{
    [Fact]
    public void Una_chat_vista_si_ricorda_con_il_nome_e_la_piu_recente_e_prima()
    {
        var seen = new SeenChats();

        seen.Record("1@g.us", "Primo");
        Thread.Sleep(3);
        seen.Record("2@s.whatsapp.net", "Secondo");

        Assert.Equal(["2@s.whatsapp.net", "1@g.us"], seen.Recent().Select(c => c.ChatId));
        Assert.True(seen.Contains("1@g.us"));
        Assert.False(seen.Contains("3@g.us"));
    }

    [Fact]
    public void Il_nome_gia_noto_non_si_perde_se_la_volta_dopo_manca()
    {
        var seen = new SeenChats();
        seen.Record("1@s.whatsapp.net", "Anna");

        seen.Record("1@s.whatsapp.net", null);   // un gruppo non ha il nome del mittente
        seen.Record("1@s.whatsapp.net", "   ");

        Assert.Equal("Anna", Assert.Single(seen.Recent()).Name);
    }

    [Fact]
    public void Il_nome_cambiato_si_aggiorna()
    {
        var seen = new SeenChats();
        seen.Record("1@s.whatsapp.net", "Anna");

        seen.Record("1@s.whatsapp.net", " Anna Rossi ");

        Assert.Equal("Anna Rossi", Assert.Single(seen.Recent()).Name);
    }

    [Fact]
    public void Se_ne_tengono_al_massimo_venti_e_si_perdono_le_piu_vecchie()
    {
        var seen = new SeenChats();
        for (var i = 1; i <= SeenChats.Max + 5; i++)
        {
            seen.Record($"{i}@g.us", $"Chat {i}");
            Thread.Sleep(2);
        }

        var recent = seen.Recent();

        Assert.Equal(SeenChats.Max, recent.Count);
        Assert.Equal("25@g.us", recent[0].ChatId);
        Assert.False(seen.Contains("1@g.us"));
        Assert.False(seen.Contains("5@g.us"));
        Assert.True(seen.Contains("6@g.us"));
    }

    [Fact]
    public void Dimenticare_una_chat_la_toglie()
    {
        var seen = new SeenChats();
        seen.Record("1@g.us", "Primo");

        seen.Forget("1@g.us");
        seen.Forget("non-esiste@g.us"); // non è un errore

        Assert.Empty(seen.Recent());
    }
}

public class WorkGateTests
{
    [Fact]
    public async Task Il_semaforo_e_occupato_solo_finche_qualcuno_lavora()
    {
        var gate = new WorkGate();
        Assert.False(gate.IsBusy);

        var turn = await gate.EnterAsync(TestContext.Current.CancellationToken);
        Assert.True(gate.IsBusy);

        turn.Dispose();
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public async Task Chi_arriva_dopo_aspetta_che_il_primo_finisca()
    {
        var gate = new WorkGate();
        var first = await gate.EnterAsync(TestContext.Current.CancellationToken);

        var second = gate.EnterAsync(TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted); // il cambio di modello (o una risposta) in corso: gli altri aspettano

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Dispose();
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public async Task Liberare_due_volte_lo_stesso_turno_non_apre_il_semaforo_a_due_persone()
    {
        var gate = new WorkGate();
        var first = await gate.EnterAsync(TestContext.Current.CancellationToken);
        first.Dispose();
        first.Dispose(); // un Dispose di troppo non deve creare un secondo posto

        using var second = await gate.EnterAsync(TestContext.Current.CancellationToken);
        var third = gate.EnterAsync(TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.False(third.IsCompleted);
    }

    [Fact]
    public async Task Aspettare_si_puo_annullare()
    {
        var gate = new WorkGate();
        using var first = await gate.EnterAsync(TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();

        var waiting = gate.EnterAsync(cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(gate.IsBusy); // il primo ha ancora il suo turno
    }
}

public class LogBufferTests
{
    private static (LogBuffer Buffer, Serilog.ILogger Logger) Create()
    {
        var buffer = new LogBuffer();
        var logger = new LoggerConfiguration().Enrich.With(new GroupSeparatorEnricher()).WriteTo.Sink(buffer).CreateLogger();
        return (buffer, logger);
    }

    [Fact]
    public void Una_riga_arriva_con_livello_origine_e_testo_gia_scritto()
    {
        var (buffer, logger) = Create();

        logger.ForContext("SourceContext", "Eren.Server.IncomingHandler").Information("Messaggio salvato: chat={ChatId} lunghezza={Length}", "1@g.us", 42);

        var line = Assert.Single(buffer.Snapshot());
        Assert.Equal((LogEventLevel.Information, "IncomingHandler"), (line.Level, line.Source)); // dell'origine resta solo il nome della classe
        Assert.Contains("chat=\"1@g.us\"", line.Message);
        Assert.Contains("lunghezza=42", line.Message);
        Assert.False(line.EndsGroup);
    }

    [Fact]
    public void La_riga_che_chiude_un_messaggio_lo_dice()
    {
        var (buffer, logger) = Create();

        logger.Information("Messaggio salvato");
        logger.Information("Lavoro concluso: chat={ChatId} esito={Outcome}", "1@g.us", "ok");

        Assert.Equal([false, true], buffer.Snapshot().Select(l => l.EndsGroup));
    }

    [Fact]
    public void Un_errore_mostra_il_tipo_e_il_messaggio_ma_non_lo_stack()
    {
        var (buffer, logger) = Create();

        logger.Error(new InvalidOperationException("boom"), "Qualcosa è andato storto");

        var message = Assert.Single(buffer.Snapshot()).Message;
        Assert.Contains("[InvalidOperationException: boom]", message);
        Assert.DoesNotContain(" at ", message);
    }

    [Fact]
    public void Ne_tiene_al_massimo_mille_buttando_le_piu_vecchie_e_i_numeri_non_si_ripetono()
    {
        var (buffer, logger) = Create();

        for (var i = 1; i <= LogBuffer.Capacity + 50; i++)
            logger.Information("riga {N}", i);

        var lines = buffer.Snapshot();
        Assert.Equal(LogBuffer.Capacity, lines.Count);
        Assert.Contains("riga 51", lines[0].Message);
        Assert.Equal(LogBuffer.Capacity + 50, lines[^1].Number);
        Assert.Equal(lines.Count, lines.Select(l => l.Number).Distinct().Count());
    }

    [Fact]
    public void Chi_ascolta_riceve_ogni_riga_nuova_e_dopo_pulisci_il_buffer_e_vuoto()
    {
        var (buffer, logger) = Create();
        var received = new List<string>();
        buffer.Added += line => received.Add(line.Message);

        logger.Information("uno");
        logger.Warning("due");
        buffer.Clear();

        Assert.Equal(["uno", "due"], received);
        Assert.Empty(buffer.Snapshot());
    }

    [Fact]
    public async Task Scrivere_da_molti_thread_non_rompe_il_buffer()
    {
        var (buffer, logger) = Create();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
                logger.Information("thread {T} riga {I}", t, i);
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(800, buffer.Snapshot().Count);
    }
}

public sealed class BridgeLogTailTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eren-bridge-log-test-{Guid.NewGuid():N}");
    private string Dir(string name = "bridge")
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Scrive righe come il bridge: il file resta aperto in scrittura e ogni riga si vede subito.</summary>
    private sealed class FakeBridgeWriter(string path) : IDisposable
    {
        private readonly StreamWriter _writer = new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        public void Line(string text) => _writer.WriteLine(text);
        public void Dispose() => _writer.Dispose();
    }

    [Fact]
    public void Senza_cartelle_o_senza_file_non_c_e_niente_da_leggere_e_non_e_un_errore()
    {
        Assert.Empty(new BridgeLogTail([Path.Combine(_root, "non-esiste")]).ReadNew());
        Assert.Empty(new BridgeLogTail([Dir()]).ReadNew());
    }

    [Fact]
    public void La_prima_lettura_da_le_ultime_righe_e_le_successive_solo_le_nuove_anche_con_il_file_aperto_dal_bridge()
    {
        var file = Path.Combine(Dir(), "bridge_2026-12-17-21-00-00.log");
        using var bridge = new FakeBridgeWriter(file); // come il bridge vero: tiene il file aperto
        for (var i = 1; i <= 5; i++)
            bridge.Line($"riga {i}");
        var tail = new BridgeLogTail([Dir()]);

        Assert.Equal(["riga 4", "riga 5"], tail.ReadNew(initialLines: 2));
        Assert.Empty(tail.ReadNew());

        bridge.Line("riga 6");
        bridge.Line("riga 7");
        Assert.Equal(["riga 6", "riga 7"], tail.ReadNew());
        Assert.Empty(tail.ReadNew());
    }

    [Fact]
    public void Un_file_piu_corto_di_prima_si_rilegge_da_capo()
    {
        var file = Path.Combine(Dir(), "bridge_2026-12-17-21-00-00.log");
        File.WriteAllLines(file, ["vecchia 1", "vecchia 2", "vecchia 3"]);
        var tail = new BridgeLogTail([Dir()]);
        tail.ReadNew();

        File.WriteAllLines(file, ["nuova"]); // riscritto da capo

        Assert.Equal(["nuova"], tail.ReadNew());
    }

    [Fact]
    public void Se_il_bridge_riparte_si_passa_al_file_nuovo()
    {
        var old = Path.Combine(Dir(), "bridge_2026-12-17-21-00-00.log");
        File.WriteAllLines(old, ["vecchio avvio"]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        var tail = new BridgeLogTail([Dir()]);
        Assert.Equal(["vecchio avvio"], tail.ReadNew());

        File.WriteAllLines(Path.Combine(Dir(), "bridge_2026-12-17-22-00-00.log"), ["nuovo avvio 1", "nuovo avvio 2"]);

        Assert.Equal(["nuovo avvio 1", "nuovo avvio 2"], tail.ReadNew()); // dal file nuovo, tutto (è la sua prima lettura)
    }

    [Fact]
    public void Tra_piu_cartelle_si_guarda_il_file_piu_recente_e_si_ignorano_gli_altri_nomi()
    {
        var a = Path.Combine(Dir("a"), "bridge_2026-12-17-10-00-00.log");
        var b = Path.Combine(Dir("b"), "bridge_2026-12-17-09-00-00.log");
        File.WriteAllLines(a, ["da a"]);
        File.WriteAllLines(b, ["da b"]);
        File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddMinutes(-30));
        File.SetLastWriteTimeUtc(b, DateTime.UtcNow);
        File.WriteAllLines(Path.Combine(Dir("b"), "altro.log"), ["non è del bridge"]); // il più recente di tutti, ma non è un log del bridge
        File.SetLastWriteTimeUtc(Path.Combine(Dir("b"), "altro.log"), DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(["da b"], new BridgeLogTail([Dir("a"), Dir("b")]).ReadNew());
    }
}

public sealed class AvatarServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"eren-avatar-test-{Guid.NewGuid():N}");
    private readonly FakeChatInfoHandler _bridge = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private const string Chat = "120363000000000001@g.us";

    public AvatarServiceTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private AvatarService NewService() => new(
        new BridgeClient(new HttpClient(_bridge) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance),
        Options.Create(new DatabaseSettings { Path = Path.Combine(_folder, "test.db") }), NullLogger<AvatarService>.Instance, _clock);

    private string[] CachedFiles() => Directory.Exists(Path.Combine(_folder, "avatars")) ? Directory.GetFiles(Path.Combine(_folder, "avatars")) : [];

    [Fact]
    public async Task La_foto_si_chiede_al_bridge_una_volta_e_poi_si_legge_dalla_cache()
    {
        _bridge.Picture = Jpeg;
        var service = NewService();

        var first = await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);
        var second = await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        Assert.Equal(Jpeg, first);
        Assert.Equal(Jpeg, second);
        Assert.Equal(1, _bridge.Requests);
    }

    [Fact]
    public async Task Dopo_sette_giorni_la_foto_si_rinfresca()
    {
        _bridge.Picture = Jpeg;
        var service = NewService();
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        _clock.Advance(AvatarService.PictureLife - TimeSpan.FromMinutes(1));
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);
        Assert.Equal(1, _bridge.Requests); // ancora valida

        _bridge.Picture = new byte[] { 9, 9, 9 };
        _clock.Advance(TimeSpan.FromMinutes(2));
        var renewed = await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        Assert.Equal(2, _bridge.Requests);
        Assert.Equal(new byte[] { 9, 9, 9 }, renewed);
    }

    [Fact]
    public async Task Una_chat_senza_foto_si_ricorda_per_un_giorno_e_poi_si_richiede()
    {
        _bridge.Picture = null;
        var service = NewService();

        Assert.Null(await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken));
        Assert.Null(await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken));
        Assert.Equal(1, _bridge.Requests);

        _clock.Advance(AvatarService.MissingLife + TimeSpan.FromMinutes(1));
        _bridge.Picture = Jpeg;
        Assert.Equal(Jpeg, await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken)); // nel frattempo la foto è comparsa
        Assert.Equal(2, _bridge.Requests);
        Assert.DoesNotContain(CachedFiles(), f => f.EndsWith(".none")); // il «non c'è» vecchio si è tolto
    }

    [Fact]
    public async Task Con_il_bridge_spento_non_si_insiste_per_un_minuto_e_si_tiene_la_foto_vecchia()
    {
        _bridge.Picture = Jpeg;
        var service = NewService();
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);
        _clock.Advance(AvatarService.PictureLife + TimeSpan.FromHours(1)); // la foto è scaduta...
        _bridge.Down = true;                                               // ...e il bridge non risponde

        var stale1 = await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);
        var stale2 = await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        Assert.Equal(Jpeg, stale1);
        Assert.Equal(Jpeg, stale2);
        Assert.Equal(2, _bridge.Requests); // una per la prima foto, UNA sola dopo la scadenza (la seconda chiamata non insiste)

        _clock.Advance(TimeSpan.FromMinutes(2));
        _bridge.Down = false;
        _bridge.Picture = new byte[] { 7 };
        Assert.Equal(new byte[] { 7 }, await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken)); // passato il minuto si riprova
    }

    [Fact]
    public async Task Con_il_bridge_spento_e_nessuna_foto_in_cache_non_c_e_niente()
    {
        _bridge.Down = true;

        Assert.Null(await NewService().GetPictureAsync(Chat, TestContext.Current.CancellationToken));
        Assert.Empty(CachedFiles()); // «bridge spento» non si ricorda come «questa chat non ha foto»
    }

    [Fact]
    public async Task Dimenticare_una_chat_toglie_la_sua_foto_dalla_cache()
    {
        _bridge.Picture = Jpeg;
        var service = NewService();
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        service.Forget(Chat);
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken);

        Assert.Equal(2, _bridge.Requests);
    }

    [Theory]
    [InlineData("120363000000000001@g.us")]
    [InlineData("../../../etc/passwd@g.us")]
    [InlineData("a/b\\c:d*e?f@s.whatsapp.net")]
    public async Task I_file_della_cache_hanno_un_nome_ricavato_dall_id_e_non_escono_dalla_cartella(string chatId)
    {
        _bridge.Picture = Jpeg;

        await NewService().GetPictureAsync(chatId, TestContext.Current.CancellationToken);

        var file = Assert.Single(CachedFiles());
        Assert.Matches(@"^[0-9a-f]{32}\.jpg$", Path.GetFileName(file));
        Assert.Equal(Path.Combine(_folder, "avatars"), Path.GetDirectoryName(file));
    }

    [Fact]
    public async Task Per_precompilare_il_nome_si_chiede_sempre_al_bridge_e_la_foto_si_salva()
    {
        _bridge.Name = "Cena del venerdì";
        _bridge.Picture = Jpeg;
        var service = NewService();

        var first = await service.GetInfoAsync(Chat, TestContext.Current.CancellationToken);
        await service.GetInfoAsync(Chat, TestContext.Current.CancellationToken);
        await service.GetPictureAsync(Chat, TestContext.Current.CancellationToken); // la foto è già in cache: nessuna richiesta in più

        Assert.Equal("Cena del venerdì", first!.Name);
        Assert.Equal(2, _bridge.Requests);
    }

    [Fact]
    public async Task Le_informazioni_con_il_bridge_spento_sono_null()
    {
        _bridge.Down = true;

        Assert.Null(await NewService().GetInfoAsync(Chat, TestContext.Current.CancellationToken));
    }
}

public sealed class ModelAdminTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"eren-model-test-{Guid.NewGuid():N}");
    private ServiceProvider _services = null!;
    private SettingsStore _settings = null!;
    private readonly WorkGate _gate = new();
    private readonly Channel<ReplyJob> _queue = Channel.CreateUnbounded<ReplyJob>();

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={Path.Combine(_folder, "test.db")}")).BuildServiceProvider();
        var factory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        await ErenDb.MigrateAsync(factory);
        _settings = new SettingsStore(factory);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Un finto «lms» (script di shell): ricorda quale modello è caricato in loaded.txt e ne elenca tre scaricati. Solo Linux e macOS.</summary>
    private string WriteFakeLms(string loaded)
    {
        File.WriteAllText(Path.Combine(_folder, "loaded.txt"), loaded);
        var path = Path.Combine(_folder, "lms");
        File.WriteAllText(path, """
            #!/bin/sh
            D="$(dirname "$0")"
            case "$1 $2" in
              "server status") echo '{"running":true,"port":1234}';;
              "ps --json") N=$(cat "$D/loaded.txt"); if [ -n "$N" ]; then echo "[{\"identifier\":\"$N\",\"modelKey\":\"$N\",\"contextLength\":8192,\"parallel\":1}]"; else echo "[]"; fi;;
              "unload --all") : > "$D/loaded.txt";;
              "load "*) echo "$@" > "$D/last_load.txt"; echo "$2" > "$D/loaded.txt";;
              "ls --json") echo "Starting local model service..."; echo '[{"type":"llm","modelKey":"zeta","displayName":"Zeta","sizeBytes":3000000000},{"type":"embedding","modelKey":"embed","displayName":"Embed","sizeBytes":90000000},{"type":"llm","modelKey":"alfa","displayName":"Alfa","sizeBytes":5500000000}]';;
              *) exit 0;;
            esac
            """.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private ModelAdmin NewAdmin(string lmsCommand, string initialModel, out ModelSelection selection)
    {
        var options = Options.Create(new LmStudioSettings { Model = initialModel, LmsCommand = lmsCommand });
        selection = new ModelSelection(options);
        var lm = new LmStudio(options, NullLogger<LmStudio>.Instance, selection);
        return new ModelAdmin(lm, selection, _settings, _gate, _queue, NullLogger<ModelAdmin>.Instance);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nome\ncon a capo")]
    public async Task Un_nome_vuoto_o_con_caratteri_di_controllo_si_rifiuta(string model)
    {
        var admin = NewAdmin("/non/esiste", "vecchio", out var selection);

        var result = await admin.ChangeAsync(model, TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal("vecchio", selection.Name);
    }

    [Fact]
    public async Task Un_nome_lunghissimo_si_rifiuta()
    {
        var admin = NewAdmin("/non/esiste", "vecchio", out var selection);

        Assert.False((await admin.ChangeAsync(new string('x', 201), TestContext.Current.CancellationToken)).Ok);
        Assert.Equal("vecchio", selection.Name);
    }

    [Fact]
    public async Task Lo_stesso_modello_gia_in_uso_non_si_ricarica()
    {
        var admin = NewAdmin("/non/esiste", "vecchio", out _);

        var result = await admin.ChangeAsync("vecchio", TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains("già", result.Message);
    }

    [Fact]
    public async Task Con_dei_messaggi_in_coda_il_cambio_non_parte()
    {
        var admin = NewAdmin("/non/esiste", "vecchio", out var selection);
        _queue.Writer.TryWrite(new ReplyJob("1@g.us", "m1"));

        Assert.False(admin.IsIdle);
        var result = await admin.ChangeAsync("nuovo", TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains("coda", result.Message);
        Assert.Equal("vecchio", selection.Name); // nessun cambio a metà
    }

    [Fact]
    public async Task Con_una_risposta_in_corso_il_cambio_non_parte()
    {
        var admin = NewAdmin("/non/esiste", "vecchio", out var selection);
        using var turn = await _gate.EnterAsync(TestContext.Current.CancellationToken);

        Assert.False(admin.IsIdle);
        Assert.False((await admin.ChangeAsync("nuovo", TestContext.Current.CancellationToken)).Ok);
        Assert.Equal("vecchio", selection.Name);
    }

    [Fact]
    public async Task Se_il_caricamento_fallisce_resta_il_modello_di_prima_e_non_si_salva_niente()
    {
        var admin = NewAdmin(Path.Combine(_folder, "lms-che-non-esiste"), "vecchio", out var selection);

        var result = await admin.ChangeAsync("nuovo", TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains("Resta vecchio", result.Message);
        Assert.Equal("vecchio", selection.Name);
        Assert.Null(_settings.Get(SettingKeys.Model)); // dopo un riavvio vale ancora il modello di prima
        Assert.True(admin.IsIdle);                     // e il semaforo è libero: le risposte ripartono
    }

    [Fact]
    public async Task Un_cambio_riuscito_carica_il_modello_lo_ricorda_e_libera_il_semaforo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "il finto lms è uno script di shell");
        var admin = NewAdmin(WriteFakeLms("vecchio"), "vecchio", out var selection);

        var result = await admin.ChangeAsync("nuovo", TestContext.Current.CancellationToken);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("nuovo", selection.Name);
        Assert.Equal("nuovo", admin.Current);
        Assert.Equal("nuovo", _settings.Get(SettingKeys.Model)); // vale anche dopo un riavvio
        Assert.Equal("nuovo", (await File.ReadAllTextAsync(Path.Combine(_folder, "loaded.txt"), TestContext.Current.CancellationToken)).Trim());
        Assert.Contains("--context-length 8192", await File.ReadAllTextAsync(Path.Combine(_folder, "last_load.txt"), TestContext.Current.CancellationToken)); // con i parametri delle impostazioni
        Assert.True(admin.IsIdle);
    }

    [Fact]
    public async Task L_elenco_dei_modelli_scaricati_salta_gli_embedding_e_il_testo_prima_del_json_ed_e_in_ordine()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "il finto lms è uno script di shell");
        var admin = NewAdmin(WriteFakeLms(""), "alfa", out _);

        var models = await admin.ListDownloadedAsync(TestContext.Current.CancellationToken);

        Assert.Equal([("alfa", "Alfa", 5_500_000_000L), ("zeta", "Zeta", 3_000_000_000L)], models.Select(m => (m.Key, m.Name, m.SizeBytes)));
    }
}
