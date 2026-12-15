// Test di create_reminder: il modello propone testo e momento dell'evento (dati NON fidati), il codice valida, calcola l'ora dell'avviso e salva.
// Orologio finto (lunedì 14 dicembre 2026, 11:00 a Roma), database temporaneo. In fondo, prove ESPLICITE con LM Studio vero.

using System.Text.Json;
using Eren.Server.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

public class CreateReminderToolTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";
    private const string OtherGroup = "120363000000000002@g.us";

    // lunedì 14 dicembre 2026, 10:00 UTC = 11:00 a Roma (inverno: UTC+1)
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeClock _clock = new(Start);
    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"eren-create-reminder-test-{Guid.NewGuid():N}.db");
    private readonly FakeBridgeHandler _bridge = new();
    private ServiceProvider _services = null!;
    private IDbContextFactory<ErenDb> _dbFactory = null!;
    private ReminderService _service = null!;
    private CreateReminderTool _tool = null!;
    private ToolContext _context = null!;
    private ToolContext _otherContext = null!;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={_databaseFile}")).BuildServiceProvider();
        _dbFactory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        await ErenDb.MigrateAsync(_dbFactory);
        await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [Group, OtherGroup] });

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var other = await db.Chats.SingleAsync(c => c.ChatId == OtherGroup, TestContext.Current.CancellationToken);
        other.ReminderLeadMinutes = 15; // un'altra chat con un anticipo diverso
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _context = new ToolContext(await db.Chats.AsNoTracking().SingleAsync(c => c.ChatId == Group, TestContext.Current.CancellationToken), "m1");
        _otherContext = new ToolContext(await db.Chats.AsNoTracking().SingleAsync(c => c.ChatId == OtherGroup, TestContext.Current.CancellationToken), "m2");

        var bridge = new BridgeClient(new HttpClient(_bridge) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);
        _service = new ReminderService(_dbFactory, bridge, _clock, NullLogger<ReminderService>.Instance);
        _tool = new CreateReminderTool(_dbFactory, _service, _clock);
    }

    public async ValueTask DisposeAsync()
    {
        await _service.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _databaseFile, _databaseFile + "-wal", _databaseFile + "-shm" })
            File.Delete(file);
    }

    private Task<ToolResult> RunAsync(string json, ToolContext? context = null) =>
        _tool.ExecuteAsync(context ?? _context, json, TestContext.Current.CancellationToken);

    private async Task<List<Reminder>> RemindersAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        return await db.Reminders.AsNoTracking().OrderBy(r => r.Id).ToListAsync(TestContext.Current.CancellationToken);
    }

    private static long Unix(int y, int mo, int d, int h, int mi) => new DateTimeOffset(y, mo, d, h, mi, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    // ---------- lo schema che vede il modello ----------

    [Fact]
    public void Lo_schema_ha_quattro_campi_ma_solo_il_testo_e_obbligatorio_e_non_c_e_il_chat_id()
    {
        using var schema = JsonDocument.Parse(_tool.ParametersSchema);

        Assert.Equal(["text", "when", "in_minutes", "minutes_before"], schema.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["text"], schema.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("chat_id", _tool.ParametersSchema);
    }

    // ---------- creare: quando c'è l'evento e quando si avvisa ----------

    [Fact]
    public async Task Con_una_data_e_un_ora_l_evento_e_in_ora_di_Roma_e_l_avviso_arriva_con_l_anticipo_della_chat()
    {
        var result = await RunAsync("""{"text":"Cena da Luigi","when":"2026-12-19T20:30"}""");

        Assert.False(result.IsError);
        Assert.Equal("Promemoria creato: «Cena da Luigi». Evento: sabato 19 dicembre alle 20:30. Avviso: sabato 19 dicembre alle 20:00 (30 minuti prima).", result.Text);
        var reminder = Assert.Single(await RemindersAsync());
        Assert.Equal((Group, "Cena da Luigi", Unix(2026, 12, 19, 19, 30), Unix(2026, 12, 19, 19, 0), ReminderStatus.Pending),
            (reminder.ChatId, reminder.Text, reminder.EventAt, reminder.RemindAt, reminder.Status)); // 20:30 a Roma sono le 19:30 UTC
    }

    [Fact]
    public async Task Con_tra_N_minuti_l_evento_lo_calcola_il_codice_dall_orologio()
    {
        var result = await RunAsync("""{"text":"Spegnere il forno","in_minutes":120}""");

        Assert.Equal("Promemoria creato: «Spegnere il forno». Evento: lunedì 14 dicembre alle 13:00. Avviso: lunedì 14 dicembre alle 12:30 (30 minuti prima).", result.Text);
        var reminder = Assert.Single(await RemindersAsync());
        Assert.Equal((Unix(2026, 12, 14, 12, 0), Unix(2026, 12, 14, 11, 30)), (reminder.EventAt, reminder.RemindAt));
    }

    [Fact]
    public async Task Un_anticipo_richiesto_vale_al_posto_di_quello_della_chat_e_l_evento_non_si_sposta()
    {
        await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00","minutes_before":60}""");

        var reminder = Assert.Single(await RemindersAsync());
        Assert.Equal((Unix(2026, 12, 19, 19, 0), Unix(2026, 12, 19, 18, 0)), (reminder.EventAt, reminder.RemindAt)); // evento alle 20:00 (19:00 UTC), avviso alle 19:00 (18:00 UTC)
    }

    [Fact]
    public async Task Anticipo_zero_avvisa_all_ora_dell_evento()
    {
        var result = await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00","minutes_before":0}""");

        Assert.EndsWith("Avviso: all'ora dell'evento.", result.Text);
        var reminder = Assert.Single(await RemindersAsync());
        Assert.Equal(reminder.EventAt, reminder.RemindAt);
    }

    [Fact]
    public async Task Ogni_chat_usa_il_suo_anticipo()
    {
        await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00"}""", _context);        // anticipo 30
        await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00"}""", _otherContext);   // anticipo 15

        var reminders = await RemindersAsync();
        Assert.Equal([1800L, 900L], reminders.Select(r => r.EventAt - r.RemindAt));
    }

    [Theory]
    [InlineData(10)]   // l'evento è tra 10 minuti, l'anticipo è 30: l'avviso sarebbe già passato
    [InlineData(30)]   // proprio al limite: l'avviso sarebbe adesso
    public async Task Se_l_evento_e_troppo_vicino_per_l_anticipo_si_avvisa_all_ora_dell_evento(int inMinutes)
    {
        var result = await RunAsync($$"""{"text":"Pasta","in_minutes":{{inMinutes}}}""");

        Assert.EndsWith("Avviso: all'ora dell'evento.", result.Text);
        var reminder = Assert.Single(await RemindersAsync());
        Assert.Equal(reminder.EventAt, reminder.RemindAt);
    }

    [Fact]
    public async Task L_ora_dell_evento_segue_l_ora_legale_estiva()
    {
        await RunAsync("""{"text":"Concerto","when":"2027-07-10T20:00"}""");

        Assert.Equal(Unix(2027, 7, 10, 18, 0), Assert.Single(await RemindersAsync()).EventAt); // a luglio Roma è UTC+2
    }

    [Theory]
    [InlineData("""{"text":"Cena","when":"2026-12-19 20:30"}""")]        // con lo spazio al posto della T
    [InlineData("""{"text":"Cena","when":"2026-12-19T20:30:00"}""")]     // con i secondi
    [InlineData("""{"text":"Cena","when":" 2026-12-19T20:30 "}""")]      // con spazi attorno
    public async Task Sono_ammesse_le_scritture_piu_comuni_della_data(string json)
    {
        Assert.False((await RunAsync(json)).IsError);
        Assert.Equal(Unix(2026, 12, 19, 19, 30), Assert.Single(await RemindersAsync()).EventAt);
    }

    [Fact]
    public async Task Il_testo_e_in_una_riga_e_un_link_resta_identico()
    {
        await RunAsync("""{"text":"Chiamata con Luca\nhttps://meet.example.com/abc-defg-hij","in_minutes":90}""");

        Assert.Equal("Chiamata con Luca https://meet.example.com/abc-defg-hij", Assert.Single(await RemindersAsync()).Text);
    }

    [Fact]
    public async Task La_chat_la_decide_il_codice_non_il_modello()
    {
        await RunAsync("""{"text":"Cena","in_minutes":90}""", _otherContext);

        Assert.Equal(OtherGroup, Assert.Single(await RemindersAsync()).ChatId);
    }

    // ---------- gli errori: non si salva niente e il modello riceve il motivo ----------

    [Theory]
    [InlineData("""{"text":"Cena"}""")]                                                                  // manca quando
    [InlineData("""{"text":"Cena","when":"2026-12-19T20:00","in_minutes":30}""")]                        // tutti e due
    [InlineData("""{"text":"Cena","when":"domani alle 20"}""")]                                          // a parole
    [InlineData("""{"text":"Cena","when":"2026-12-19"}""")]                                              // manca l'ora
    [InlineData("""{"text":"Cena","when":"2026-12-19T25:00"}""")]                                        // ora impossibile
    [InlineData("""{"text":"Cena","when":"19/12/2026 20:30"}""")]                                        // formato diverso
    [InlineData("""{"text":"Cena","when":"2026-12-19T20:30:00+01:00"}""")]                               // con il fuso
    [InlineData("""{"text":"Cena","when":"2026-12-19T19:30Z"}""")]                                       // in UTC
    [InlineData("""{"text":"Cena","when":""}""")]
    [InlineData("""{"text":"Cena","in_minutes":0}""")]                                                   // fuori dai limiti
    [InlineData("""{"text":"Cena","in_minutes":-5}""")]
    [InlineData("""{"text":"Cena","in_minutes":525601}""")]
    [InlineData("""{"text":"Cena","in_minutes":30,"minutes_before":-1}""")]
    [InlineData("""{"text":"Cena","in_minutes":30,"minutes_before":1441}""")]
    [InlineData("""{"text":"","in_minutes":30}""")]                                                     // testo vuoto
    [InlineData("""{"text":"   ","in_minutes":30}""")]                                                  // solo spazi
    [InlineData("""{"in_minutes":30}""")]                                                               // manca il testo
    [InlineData("""{"text":"Cena","in_minutes":30,"chat_id":"120363000000000002@g.us"}""")]             // il modello non sceglie la chat
    public async Task Argomenti_sbagliati_danno_un_errore_e_non_creano_niente(string json)
    {
        var result = await RunAsync(json);

        Assert.True(result.IsError, result.Text);
        Assert.StartsWith("Errore:", result.Text);
        Assert.Empty(await RemindersAsync());
    }

    [Fact]
    public async Task Un_testo_di_oltre_200_caratteri_e_un_errore()
    {
        var result = await RunAsync($$"""{"text":"{{new string('x', 201)}}","in_minutes":30}""");

        Assert.True(result.IsError);
        Assert.Empty(await RemindersAsync());
    }

    [Fact]
    public async Task Un_evento_nel_passato_e_un_errore_che_dice_che_ora_e()
    {
        var result = await RunAsync("""{"text":"Cena","when":"2026-12-14T10:30"}"""); // sono le 11:00

        Assert.True(result.IsError);
        Assert.Contains("passato", result.Text);
        Assert.Contains("lunedì 14 dicembre alle 11:00", result.Text);
        Assert.Empty(await RemindersAsync());
    }

    [Fact]
    public async Task Un_evento_a_piu_di_un_anno_e_un_errore_ma_proprio_entro_un_anno_va_bene()
    {
        Assert.True((await RunAsync("""{"text":"Troppo lontano","when":"2027-12-14T11:01"}""")).IsError); // un anno + 1 minuto (ora di Roma)
        Assert.False((await RunAsync("""{"text":"Entro l'anno","when":"2027-12-14T10:59"}""")).IsError);
        Assert.Equal("Entro l'anno", Assert.Single(await RemindersAsync()).Text);
    }

    [Fact]
    public async Task Un_orario_che_non_esiste_per_il_cambio_dell_ora_legale_e_un_errore()
    {
        var result = await RunAsync("""{"text":"Sveglia","when":"2027-03-28T02:30"}"""); // alle 02:00 le lancette vanno alle 03:00

        Assert.True(result.IsError);
        Assert.Contains("ora legale", result.Text);
        Assert.Empty(await RemindersAsync());
    }

    // ---------- i limiti ----------

    [Fact]
    public async Task Al_massimo_20_promemoria_in_attesa_per_chat_e_le_altre_chat_non_contano()
    {
        for (var i = 1; i <= CreateReminderTool.MaxPendingPerChat; i++)
            Assert.False((await RunAsync($$"""{"text":"Promemoria {{i}}","in_minutes":{{60 + i}}}""")).IsError);

        var twentyFirst = await RunAsync("""{"text":"Uno di troppo","in_minutes":500}""");

        Assert.True(twentyFirst.IsError);
        Assert.Contains("20 promemoria", twentyFirst.Text);
        Assert.Equal(20, (await RemindersAsync()).Count);
        Assert.False((await RunAsync("""{"text":"In un'altra chat","in_minutes":500}""", _otherContext)).IsError); // l'altra chat ha il suo conto
    }

    [Fact]
    public async Task I_promemoria_gia_inviati_o_annullati_non_contano_nel_limite()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            for (var i = 0; i < 25; i++)
                db.Reminders.Add(new Reminder { ChatId = Group, Text = $"vecchio {i}", EventAt = 100, RemindAt = 100, Status = i % 2 == 0 ? ReminderStatus.Sent : ReminderStatus.Cancelled });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Assert.False((await RunAsync("""{"text":"Nuovo","in_minutes":90}""")).IsError);
    }

    [Fact]
    public async Task Un_promemoria_identico_non_si_crea_due_volte_ma_uno_diverso_si()
    {
        await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00"}""");

        var again = await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00"}""");                       // il modello ripete la chiamata
        var otherTime = await RunAsync("""{"text":"Cena","when":"2026-12-19T21:00"}""");                   // un'altra ora
        var otherChat = await RunAsync("""{"text":"Cena","when":"2026-12-19T20:00"}""", _otherContext);    // un'altra chat

        Assert.False(again.IsError);
        Assert.StartsWith("Esiste già un promemoria identico", again.Text);
        Assert.StartsWith("Promemoria creato", otherTime.Text);
        Assert.StartsWith("Promemoria creato", otherChat.Text);
        Assert.Equal(3, (await RemindersAsync()).Count);
    }

    // ---------- il servizio viene svegliato ----------

    [Fact]
    public async Task Dopo_la_creazione_il_servizio_si_sveglia_e_invia_l_avviso_all_ora_giusta()
    {
        await _service.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _clock.PendingTimers > 0, "il servizio in attesa"); // nessun promemoria: dorme

        await RunAsync("""{"text":"Chiamata con Luca","in_minutes":40}"""); // evento 11:40, avviso alle 11:10 (tra 10 minuti)
        await Wait.UntilAsync(() => _clock.PendingTimers > 0, "il servizio in attesa dopo il risveglio");
        Assert.Empty(_bridge.Requests);                                       // ancora presto

        _clock.Advance(TimeSpan.FromMinutes(10));

        await Wait.UntilAsync(() => _bridge.Requests.Count >= 1, "l'avviso inviato");
        var request = Assert.Single(_bridge.Requests);
        Assert.Equal((Group, "⏰ Promemoria: Chiamata con Luca\nOggi alle 11:40"), (request.ChatId, request.Text));
    }

    // ---------- selezione e conferme false con lo strumento vero ----------

    private static readonly CreateReminderTool Real = new(null!, null!, TimeProvider.System); // per segnali e frasi: il database non serve

    [Theory]
    [InlineData("Eren, ricordami domani alle 15 di chiamare Luca", true)]
    [InlineData("mettimi un promemoria per sabato", true)]
    [InlineData("avvisami tra mezz'ora", true)]
    [InlineData("svegliami alle 7", true)]
    [InlineData("non farmi dimenticare il compleanno di Anna", true)]
    public void Le_richieste_di_ricordare_sono_un_segnale_forte(string message, bool strong)
    {
        Assert.Equal([("create_reminder", strong)], ToolSelector.Select(message, [Real]).Select(t => (t.Tool.Name, t.Strong)));
    }

    [Theory]
    [InlineData("domani ho una chiamata alle 15, ecco il link https://meet.example.com/abc")]
    [InlineData("sabato sera pizza?")]
    [InlineData("tra 10 minuti arrivo")]
    public void Gli_impegni_annunciati_sono_un_segnale_debole(string message)
    {
        Assert.Equal([("create_reminder", false)], ToolSelector.Select(message, [Real]).Select(t => (t.Tool.Name, t.Strong)));
    }

    [Theory]
    [InlineData("ciao come stai?")]
    [InlineData("quanto fa 17 più 25?")]
    [InlineData("traduci questa frase")]
    public void Una_chiacchierata_non_offre_lo_strumento(string message)
    {
        Assert.Empty(ToolSelector.Select(message, [Real]));
    }

    [Theory]
    [InlineData("Ho creato il promemoria per sabato alle 20.")]
    [InlineData("Promemoria impostato: ti avviso mezz'ora prima.")]
    [InlineData("Ti avviso io sabato.")]
    [InlineData("Fatto! Metto la sveglia per le 7.")]
    [InlineData("Ho messo un promemoria per domani.")]
    [InlineData("Sveglia impostata per le 7.")]
    [InlineData("Creando ora il promemoria per sabato alle 20.")]
    [InlineData("Ok, ti ricordo di chiamare Luca martedì 15 dicembre alle 15:00. Riceverai un avviso in anticipo.")] // una risposta vera del modello, senza aver chiamato lo strumento
    [InlineData("Certo, vi ricordo di portare le carte.")]
    [InlineData("Riceverai un promemoria mezz'ora prima.")]
    [InlineData("Grazie Anna! Ti ho creato un promemoria: tra una mezz'ora (dalle 14:30), ti scriverò di nuovo con il link della chiamata così non te la perdi. 📌")] // una risposta vera del modello: il "non" viene DOPO l'azione dichiarata
    [InlineData("Ho creato il promemoria per quando vuoi.")]      // "quando" e "vuoi" vengono dopo "creato"
    [InlineData("Promemoria impostato, non preoccuparti.")]
    public void Dire_di_aver_creato_un_promemoria_senza_lo_strumento_e_una_conferma_falsa(string answer)
    {
        Assert.Equal("create_reminder", Guards.FindFalseClaim(answer, [Real], []));
    }

    [Theory]
    [InlineData("Non ho creato nessun promemoria: mi serve l'ora.")]
    [InlineData("A che ora devo avvisarti?")]
    [InlineData("Se mi dici l'ora, ti avviso.")]
    [InlineData("Il promemoria è per sabato alle 20.")]
    [InlineData("Non ci sono promemoria in attesa.")]
    [InlineData("Ti ricordo che sabato c'è la cena.")]
    public void Domande_rifiuti_condizioni_e_informazioni_non_sono_conferme_false(string answer)
    {
        Assert.Null(Guards.FindFalseClaim(answer, [Real], []));
    }

    [Fact]
    public void Se_il_modello_non_ce_la_fa_lo_strumento_ha_un_messaggio_che_dice_cosa_scrivere()
    {
        Assert.StartsWith("Non sono riuscito a creare il promemoria.", Real.Claims.GiveUp);
        Assert.Contains("giorno e l'ora", Real.Claims.GiveUp);
    }

    [Fact]
    public void Dopo_aver_chiamato_davvero_lo_strumento_la_conferma_e_vera()
    {
        Assert.Null(Guards.FindFalseClaim("Ho creato il promemoria per sabato alle 20.", [Real], [new ToolRun("create_reminder", IsError: false)]));
    }

    // ---- prove ESPLICITE con LM Studio VERO (thinking spento): il modello usa davvero lo strumento e con i parametri giusti ----
    //   dotnet test -- --explicit only --filter-class "*CreateReminderToolTests"

    private async Task<(AgentResult Result, List<Reminder> Reminders)> AskRealModelAsync(string question)
    {
        var model = Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";
        var options = Options.Create(new LmStudioSettings { Model = model });
        var llm = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
        var agent = new Agent(llm, [_tool], NullLogger<Agent>.Instance);

        var selected = ToolSelector.Select(question, agent.Tools);
        var recent = new List<RecentMessage> { new("Anna", question, false, Start.ToUnixTimeSeconds()) };
        var prompt = new Prompts().Build(_context.Chat, recent, Start, selected); // la data del prompt è quella dell'orologio finto: lunedì 14 dicembre 2026
        var retry = new Prompts().Build(_context.Chat, recent, Start, agent.Tools.Select(t => new SelectedTool(t, true)).ToList())[0];

        var result = await agent.RunAsync(prompt, _context, TestContext.Current.CancellationToken, selected.Select(t => t.Tool).ToList(), retry);
        return (result, await RemindersAsync());
    }

    /// <summary>Come Assert.Single, ma se fallisce dice cosa ha risposto il modello e quali strumenti ha usato (utile con un modello vero).</summary>
    private static Reminder ExactlyOne(AgentResult result, List<Reminder> reminders)
    {
        Assert.True(reminders.Count == 1,
            $"promemoria creati: {reminders.Count}. Strumenti usati: [{string.Join(", ", result.ToolRuns.Select(r => $"{r.Name}{(r.IsError ? " (errore)" : "")}"))}]. Risposta del modello: {result.Text}");
        return reminders[0];
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_crea_un_promemoria_per_domani_alle_15()
    {
        var (result, reminders) = await AskRealModelAsync("Eren, ricordami domani alle 15 di chiamare Luca");

        var reminder = ExactlyOne(result, reminders);
        Assert.Equal(Unix(2026, 12, 15, 14, 0), reminder.EventAt);   // martedì 15 dicembre, 15:00 a Roma = 14:00 UTC
        Assert.Contains("Luca", reminder.Text);
        Assert.Contains(result.ToolRuns, run => run is { Name: "create_reminder", IsError: false });
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_per_tra_10_minuti_usa_in_minutes()
    {
        var (result, reminders) = await AskRealModelAsync("Eren, tra 10 minuti ricordami di spegnere il forno");

        var reminder = ExactlyOne(result, reminders);
        Assert.Equal(Start.AddMinutes(10).ToUnixTimeSeconds(), reminder.EventAt);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_con_un_anticipo_richiesto_non_sposta_l_ora_dell_evento()
    {
        var (result, reminders) = await AskRealModelAsync("Eren, ricordami sabato alle 20 la cena da Luigi, un'ora prima");

        var reminder = ExactlyOne(result, reminders);
        Assert.Equal(Unix(2026, 12, 19, 19, 0), reminder.EventAt);   // la cena resta alle 20:00 (19:00 UTC), non alle 19:00
        Assert.Equal(3600, reminder.EventAt - reminder.RemindAt);    // e l'avviso è un'ora prima
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_con_l_impegno_annunciato_e_il_link_crea_il_promemoria_con_il_link()
    {
        var (result, reminders) = await AskRealModelAsync("domani ho una chiamata alle 15, ecco il link https://meet.example.com/abc-defg-hij");

        var reminder = ExactlyOne(result, reminders);
        Assert.Equal(Unix(2026, 12, 15, 14, 0), reminder.EventAt);
        Assert.Contains("https://meet.example.com/abc-defg-hij", reminder.Text);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_per_una_chiacchierata_non_crea_niente()
    {
        var (result, reminders) = await AskRealModelAsync("Eren, ciao come stai?");

        Assert.Empty(reminders);
        Assert.Empty(result.ToolRuns);
    }
}
