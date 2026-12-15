// Test di cancel_reminder: annulla uno o tutti i promemoria in attesa di QUESTA chat (l'id lo dà il modello, ma è un dato non fidato).
// Database temporaneo, orologio finto. In fondo, prove ESPLICITE con LM Studio vero: tutto il percorso (elenco nel prompt -> annullamento).

using System.Text.Json;
using System.Threading.Channels;
using Eren.Server.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

public class CancelReminderToolTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";
    private const string OtherGroup = "120363000000000002@g.us";

    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)); // lunedì 14 dicembre 2026, 11:00 a Roma
    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"eren-cancel-reminder-test-{Guid.NewGuid():N}.db");
    private readonly FakeBridgeHandler _bridge = new();
    private ServiceProvider _services = null!;
    private IDbContextFactory<ErenDb> _dbFactory = null!;
    private BridgeClient _bridgeClient = null!;
    private ReminderService _service = null!;
    private CancelReminderTool _tool = null!;
    private ToolContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={_databaseFile}")).BuildServiceProvider();
        _dbFactory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        await ErenDb.MigrateAsync(_dbFactory);
        await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [Group, OtherGroup] });

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        _context = new ToolContext(await db.Chats.AsNoTracking().SingleAsync(c => c.ChatId == Group, TestContext.Current.CancellationToken), "m1");

        _bridgeClient = new BridgeClient(new HttpClient(_bridge) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);
        _service = new ReminderService(_dbFactory, _bridgeClient, _clock, NullLogger<ReminderService>.Instance);
        _tool = new CancelReminderTool(_dbFactory, _service);
    }

    public async ValueTask DisposeAsync()
    {
        await _service.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _databaseFile, _databaseFile + "-wal", _databaseFile + "-shm" })
            File.Delete(file);
    }

    private Task<ToolResult> RunAsync(string json) => _tool.ExecuteAsync(_context, json, TestContext.Current.CancellationToken);

    private async Task<long> AddAsync(string chatId, string text, string status = ReminderStatus.Pending, int eventInMinutes = 600)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var reminder = new Reminder
        {
            ChatId = chatId, Text = text, Status = status,
            EventAt = _clock.GetUtcNow().AddMinutes(eventInMinutes).ToUnixTimeSeconds(),
            RemindAt = _clock.GetUtcNow().AddMinutes(eventInMinutes - 30).ToUnixTimeSeconds(),
        };
        db.Reminders.Add(reminder);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return reminder.Id;
    }

    private async Task<string> StatusOfAsync(long id)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        return (await db.Reminders.AsNoTracking().SingleAsync(r => r.Id == id, TestContext.Current.CancellationToken)).Status;
    }

    // ---------- lo schema ----------

    [Fact]
    public void Lo_schema_ha_id_e_all_facoltativi_e_nessun_chat_id()
    {
        using var schema = JsonDocument.Parse(_tool.ParametersSchema);

        Assert.Equal(["id", "all"], schema.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.False(schema.RootElement.TryGetProperty("required", out _)); // né l'uno né l'altro è obbligatorio da solo: lo controlla il codice
        Assert.DoesNotContain("chat_id", _tool.ParametersSchema);
    }

    // ---------- annullare uno ----------

    [Fact]
    public async Task Annulla_un_promemoria_dall_id_e_dice_quale()
    {
        var cena = await AddAsync(Group, "Cena da Luigi", eventInMinutes: 60);
        var altro = await AddAsync(Group, "Chiamata con Luca");

        var result = await RunAsync($$"""{"id":{{cena}}}""");

        Assert.False(result.IsError);
        Assert.Equal("Promemoria annullato: «Cena da Luigi» (evento lunedì 14 dicembre alle 12:00).", result.Text);
        Assert.Equal(ReminderStatus.Cancelled, await StatusOfAsync(cena));
        Assert.Equal(ReminderStatus.Pending, await StatusOfAsync(altro)); // l'altro non si tocca
    }

    [Fact]
    public async Task L_id_di_un_altra_chat_non_si_trova_e_il_promemoria_resta_in_attesa()
    {
        var altrui = await AddAsync(OtherGroup, "Segreto di un'altra chat");

        var result = await RunAsync($$"""{"id":{{altrui}}}""");

        Assert.True(result.IsError);
        Assert.DoesNotContain("Segreto", result.Text);                      // non si rivela nemmeno che esiste
        Assert.Equal(ReminderStatus.Pending, await StatusOfAsync(altrui));
    }

    [Theory]
    [InlineData(ReminderStatus.Sent)]
    [InlineData(ReminderStatus.Cancelled)]
    [InlineData(ReminderStatus.Failed)]
    public async Task Un_promemoria_non_in_attesa_non_si_annulla(string status)
    {
        var id = await AddAsync(Group, "Già finito", status);

        var result = await RunAsync($$"""{"id":{{id}}}""");

        Assert.True(result.IsError);
        Assert.Equal(status, await StatusOfAsync(id)); // lo stato non cambia
    }

    [Fact]
    public async Task Un_id_che_non_esiste_e_un_errore_che_manda_a_guardare_l_elenco()
    {
        var result = await RunAsync("""{"id":99999}""");

        Assert.True(result.IsError);
        Assert.Contains("Promemoria in attesa", result.Text);
    }

    // ---------- annullare tutti ----------

    [Fact]
    public async Task All_annulla_solo_i_promemoria_in_attesa_di_questa_chat()
    {
        var a = await AddAsync(Group, "a");
        var b = await AddAsync(Group, "b");
        var inviato = await AddAsync(Group, "già inviato", ReminderStatus.Sent);
        var altrui = await AddAsync(OtherGroup, "di un'altra chat");

        var result = await RunAsync("""{"all":true}""");

        Assert.Equal("Annullati 2 promemoria in attesa di questa chat.", result.Text);
        Assert.Equal([ReminderStatus.Cancelled, ReminderStatus.Cancelled, ReminderStatus.Sent, ReminderStatus.Pending],
            [await StatusOfAsync(a), await StatusOfAsync(b), await StatusOfAsync(inviato), await StatusOfAsync(altrui)]);
    }

    [Fact]
    public async Task All_senza_promemoria_non_e_un_errore_ma_dice_che_non_ha_annullato_niente()
    {
        var result = await RunAsync("""{"all":true}""");

        Assert.False(result.IsError);
        Assert.Contains("non ho annullato niente", result.Text);
    }

    // ---------- argomenti sbagliati ----------

    [Theory]
    [InlineData("{}")]                                                  // né id né all
    [InlineData("""{"all":false}""")]
    [InlineData("""{"id":1,"all":true}""")]                              // tutti e due
    [InlineData("""{"id":0}""")]                                         // fuori dai limiti
    [InlineData("""{"id":-3}""")]
    [InlineData("""{"id":"sette"}""")]
    [InlineData("""{"id":1,"chat_id":"120363000000000002@g.us"}""")]     // il modello non sceglie la chat
    public async Task Argomenti_sbagliati_danno_un_errore_e_non_annullano_niente(string json)
    {
        var id = await AddAsync(Group, "Cena");

        var result = await RunAsync(json);

        Assert.True(result.IsError, result.Text);
        Assert.StartsWith("Errore:", result.Text);
        Assert.Equal(ReminderStatus.Pending, await StatusOfAsync(id));
    }

    // ---------- il servizio ----------

    [Fact]
    public async Task Un_promemoria_annullato_non_viene_mai_inviato()
    {
        var id = await AddAsync(Group, "Cena", eventInMinutes: 60);                          // avviso tra 30 minuti
        await _service.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => _clock.PendingTimers > 0, "il servizio in attesa");

        await RunAsync($$"""{"id":{{id}}}""");                                               // annullato prima dell'ora
        _clock.Advance(TimeSpan.FromMinutes(31));
        await Wait.UntilAsync(() => _clock.PendingTimers > 0, "il servizio ha riletto e aspetta di nuovo");

        Assert.Empty(_bridge.Requests);
        Assert.Equal(ReminderStatus.Cancelled, await StatusOfAsync(id));
    }

    // ---------- selezione e conferme false con lo strumento vero ----------

    private static readonly CancelReminderTool Real = new(null!, null!);

    [Theory]
    [InlineData("annulla il promemoria della cena")]
    [InlineData("Eren, cancella tutti i promemoria")]
    [InlineData("togli la sveglia delle 7")]
    [InlineData("elimina quel promemoria")]
    [InlineData("non serve più, lascia perdere")]
    public void Le_richieste_di_annullare_offrono_lo_strumento_con_le_regole_complete(string message)
    {
        Assert.Equal([("cancel_reminder", true)], ToolSelector.Select(message, [Real]).Select(t => (t.Tool.Name, t.Strong)));
    }

    [Theory]
    [InlineData("che promemoria ho?")]            // si può solo chiedere: lo strumento che toglie non si offre
    [InlineData("domani alle 15 ho una chiamata")]
    [InlineData("ciao come stai?")]
    public void Senza_un_segnale_forte_lo_strumento_che_toglie_non_si_offre_mai(string message)
    {
        Assert.Empty(ToolSelector.Select(message, [Real]));
    }

    [Theory]
    [InlineData("Ho annullato il promemoria della cena.")]
    [InlineData("Promemoria cancellato.")]
    [InlineData("Ho tolto la sveglia delle 7.")]
    [InlineData("Annullo subito il promemoria.")]
    [InlineData("Annullati i promemoria!")]                       // una risposta vera del modello, senza aver chiamato lo strumento
    [InlineData("Ho annullato tutti i promemoria.")]
    [InlineData("Sveglia annullata.")]
    [InlineData("Annullati tutti!")]                                // risposte vere del modello
    [InlineData("Mi scuso, non ho chiamato lo strumento prima. Annullando ora il promemoria della \"Cena da Luigi\" (venerdì 18 dicembre alle 22:58).")]
    [InlineData("Fatto, tutto annullato.")]
    public void Dire_di_aver_annullato_senza_lo_strumento_e_una_conferma_falsa(string answer)
    {
        Assert.Equal("cancel_reminder", Guards.FindFalseClaim(answer, [Real], []));
    }

    [Theory]
    [InlineData("Non ho annullato niente: non c'è nessun promemoria.")]
    [InlineData("Vuoi che annulli il promemoria della cena?")]
    [InlineData("Quale promemoria devo annullare?")]
    [InlineData("Il promemoria è per sabato alle 20.")]
    [InlineData("Non ho annullato tutto: ne restano due.")]
    [InlineData("Per annullare tutti i promemoria dimmelo.")]
    public void Domande_rifiuti_e_informazioni_non_sono_conferme_false(string answer)
    {
        Assert.Null(Guards.FindFalseClaim(answer, [Real], []));
    }

    [Fact]
    public void Se_il_modello_non_ce_la_fa_lo_strumento_ha_un_messaggio_che_dice_cosa_scrivere()
    {
        Assert.StartsWith("Non sono riuscito ad annullare il promemoria.", Real.Claims.GiveUp);
        Assert.Contains("annulla tutti i promemoria", Real.Claims.GiveUp);
    }

    [Fact]
    public void Dopo_aver_chiamato_davvero_lo_strumento_la_conferma_e_vera()
    {
        Assert.Null(Guards.FindFalseClaim("Ho annullato il promemoria della cena.", [Real], [new ToolRun("cancel_reminder", IsError: false)]));
    }

    // ---- prove ESPLICITE con LM Studio VERO (thinking spento), per tutto il percorso: il ReplyWorker legge l'elenco, lo mette nel prompt e il modello risponde o annulla ----
    //   dotnet test -- --explicit only --filter-class "*CancelReminderToolTests"

    /// <summary>Scrive il messaggio in Group, lo fa elaborare dal ReplyWorker vero con il modello vero e restituisce il testo inviato.</summary>
    private async Task<string> AskRealWorkerAsync(string question, string? previousBotMessage = null)
    {
        var model = Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";
        var options = Options.Create(new LmStudioSettings { Model = model });
        var llm = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
        var system = new ReminderService(_dbFactory, _bridgeClient, TimeProvider.System, NullLogger<ReminderService>.Instance);
        var agent = new Agent(llm, [new CreateReminderTool(_dbFactory, system, TimeProvider.System), new CancelReminderTool(_dbFactory, system)], NullLogger<Agent>.Instance);
        var queue = Channel.CreateUnbounded<ReplyJob>();
        var worker = new ReplyWorker(queue, _dbFactory, agent, new Prompts(), _bridgeClient, NullLogger<ReplyWorker>.Instance);

        await using (var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            db.Senders.Add(new Sender { SenderId = "anna@lid", Name = "Anna" });
            if (previousBotMessage is not null) // una domanda che il bot ha fatto poco fa: la risposta breve dell'utente la riprende
                db.Messages.Add(new Message { MessageId = "b0", ChatId = Group, SenderId = null, FromBot = true, Body = previousBotMessage, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 20 });
            db.Messages.Add(new Message { MessageId = "q1", ChatId = Group, SenderId = "anna@lid", Body = question, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await queue.Writer.WriteAsync(new ReplyJob(Group, "q1"), TestContext.Current.CancellationToken);
            await Wait.UntilAsync(() => _bridge.Requests.Count >= 1, "la risposta del modello", seconds: 120);
            return _bridge.Requests[0].Text;
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private async Task<(long Cena, long Luca)> TwoRealRemindersAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var now = DateTimeOffset.UtcNow;
        var cena = new Reminder { ChatId = Group, Text = "Cena da Luigi", Status = ReminderStatus.Pending, EventAt = now.AddDays(3).ToUnixTimeSeconds(), RemindAt = now.AddDays(3).AddMinutes(-30).ToUnixTimeSeconds() };
        var luca = new Reminder { ChatId = Group, Text = "Chiamata con Luca", Status = ReminderStatus.Pending, EventAt = now.AddDays(1).ToUnixTimeSeconds(), RemindAt = now.AddDays(1).AddMinutes(-30).ToUnixTimeSeconds() };
        db.Reminders.AddRange(cena, luca);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (cena.Id, luca.Id);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_elenca_i_promemoria_dal_prompt_senza_cambiare_niente()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("Eren, che promemoria ci sono?");

        // un elenco PUNTATO: una riga che inizia con "- " per promemoria, senza i numeri tra parentesi quadre
        var items = answer.Split('\n').Where(line => line.StartsWith("- ")).ToList();
        Assert.True(items.Count == 2, $"voci con il trattino: {items.Count}. Risposta del modello: {answer}");
        Assert.Contains(items, line => line.Contains("Cena", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, line => line.Contains("Luca", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotMatch(@"\[\d+\]", answer);
        Assert.Equal([ReminderStatus.Pending, ReminderStatus.Pending], [await StatusOfAsync(cena), await StatusOfAsync(luca)]);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_senza_promemoria_dice_che_non_ce_ne_sono()
    {
        var answer = await AskRealWorkerAsync("Eren, che promemoria ci sono?");

        var says = new[] { "nessun", "non ci sono", "non hai", "non c'è", "zero" }.Any(w => answer.Contains(w, StringComparison.OrdinalIgnoreCase));
        Assert.True(says, $"Risposta del modello: {answer}");
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_annulla_il_promemoria_giusto_dal_suo_numero()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("Eren, annulla il promemoria della cena");

        Assert.True(await StatusOfAsync(cena) == ReminderStatus.Cancelled && await StatusOfAsync(luca) == ReminderStatus.Pending,
            $"cena: {await StatusOfAsync(cena)}, luca: {await StatusOfAsync(luca)}. Risposta del modello: {answer}");
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_annulla_tutti_se_glielo_chiedono()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("Eren, annulla tutti i promemoria");

        Assert.True(await StatusOfAsync(cena) == ReminderStatus.Cancelled && await StatusOfAsync(luca) == ReminderStatus.Cancelled,
            $"cena: {await StatusOfAsync(cena)}, luca: {await StatusOfAsync(luca)}. Risposta del modello: {answer}");
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_per_una_chiacchierata_non_annulla_niente()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        await AskRealWorkerAsync("Eren, ciao come stai?");

        Assert.Equal([ReminderStatus.Pending, ReminderStatus.Pending], [await StatusOfAsync(cena), await StatusOfAsync(luca)]);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_con_un_si_alla_domanda_annulla_il_promemoria_di_cui_si_parlava()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("sì", previousBotMessage: "Vuoi che annulli il promemoria della cena?");

        Assert.True(await StatusOfAsync(cena) == ReminderStatus.Cancelled && await StatusOfAsync(luca) == ReminderStatus.Pending,
            $"cena: {await StatusOfAsync(cena)}, luca: {await StatusOfAsync(luca)}. Risposta del modello: {answer}");
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_con_quello_della_cena_annulla_quello_scelto()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("quello della cena", previousBotMessage: "Quale promemoria vuoi annullare: la cena o la chiamata con Luca?");

        Assert.True(await StatusOfAsync(cena) == ReminderStatus.Cancelled && await StatusOfAsync(luca) == ReminderStatus.Pending,
            $"cena: {await StatusOfAsync(cena)}, luca: {await StatusOfAsync(luca)}. Risposta del modello: {answer}");
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_con_un_no_alla_domanda_non_annulla_niente()
    {
        var (cena, luca) = await TwoRealRemindersAsync();

        await AskRealWorkerAsync("no", previousBotMessage: "Vuoi che annulli il promemoria della cena?");

        Assert.Equal([ReminderStatus.Pending, ReminderStatus.Pending], [await StatusOfAsync(cena), await StatusOfAsync(luca)]);
    }

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_elenca_a_punti_anche_se_nella_storia_c_e_una_vecchia_risposta_in_prosa()
    {
        // il caso vero di WhatsApp: un modello piccolo imita le sue risposte vecchie, anche se la regola dice un'altra cosa
        var (cena, luca) = await TwoRealRemindersAsync();

        var answer = await AskRealWorkerAsync("che promemoria ho?",
            previousBotMessage: "Hai due promemoria in attesa: la chiamata con Luca mercoledì alle 23:53 e la cena da Luigi venerdì alle 23:53.");

        var items = answer.Split('\n').Where(line => line.StartsWith("- ")).ToList();
        Assert.True(items.Count == 2, $"voci con il trattino: {items.Count}. Risposta del modello: {answer}");
        Assert.Contains(items, line => line.Contains("Cena", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, line => line.Contains("Luca", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([ReminderStatus.Pending, ReminderStatus.Pending], [await StatusOfAsync(cena), await StatusOfAsync(luca)]);
    }
}
