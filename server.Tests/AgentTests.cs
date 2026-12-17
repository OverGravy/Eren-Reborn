// Test di Agent: il ciclo modello -> strumento -> modello (max 3 giri) con un modello finto che segue un COPIONE.

using Eren.Server.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

public class AgentTests
{
    private const string ChatId = "120363000000000001@g.us";

    private static readonly Chat TestChat = new()
    {
        ChatId = ChatId,
        Kind = "group",
        ReplyMode = "name",
        BotName = "Eren",
        SystemPrompt = "x",
        ErrorReply = "Errore.",
        ReminderLeadMinutes = 30,
    };

    private static readonly ToolContext Context = new(TestChat, "m1");
    private static readonly LlmMessage[] Question = [new LlmMessage(LlmRole.System, "regole"), new LlmMessage(LlmRole.User, "quanto fa 17 + 25?")];

    private readonly FakeLlm _llm = new();
    private readonly ListLogger<Agent> _log = new();
    private readonly AddTool _add = new();

    private Agent CreateAgent(params ITool[] tools) => new(_llm, tools, _log);

    private Task<AgentResult> RunAsync(Agent agent) => agent.RunAsync(Question, Context, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Senza_strumenti_registrati_il_modello_non_ne_riceve()
    {
        _llm.Enqueue(FakeLlm.Says("ciao"));

        var result = await RunAsync(CreateAgent());

        Assert.Equal("ciao", result.Text);
        Assert.Empty(_llm.ToolsOffered.Single());
        Assert.Empty(result.ToolRuns);
    }

    [Fact]
    public async Task Gli_strumenti_registrati_si_offrono_al_modello_con_il_loro_schema()
    {
        _llm.Enqueue(FakeLlm.Says("ciao"));

        await RunAsync(CreateAgent(_add));

        var offered = Assert.Single(_llm.ToolsOffered.Single());
        Assert.Equal(("add_numbers", "Somma due numeri", _add.ParametersSchema), (offered.Name, offered.Description, offered.ParametersJson));
    }

    [Fact]
    public async Task Se_il_modello_risponde_a_parole_c_e_una_sola_chiamata()
    {
        _llm.Enqueue(FakeLlm.Says("Sabato è il 12."));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Sabato è il 12.", result.Text);
        Assert.Single(_llm.Calls);
        Assert.Equal(0, _add.Runs);
    }

    [Fact]
    public async Task Lo_strumento_chiesto_si_esegue_e_il_risultato_torna_al_modello()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("call_1", "add_numbers", """{"a":17,"b":25}""")), FakeLlm.Says("Fa 42"));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Fa 42", result.Text);
        Assert.Equal([new ToolRun("add_numbers", false)], result.ToolRuns);
        Assert.Equal(1, _add.Runs);

        // la seconda chiamata al modello contiene: le regole e la domanda, la SUA richiesta e il risultato dello strumento
        var second = _llm.Calls[1];
        Assert.Equal([LlmRole.System, LlmRole.User, LlmRole.Assistant, LlmRole.Tool], second.Select(m => m.Role));
        Assert.Equal("call_1", Assert.Single(second[2].ToolCalls).Id);
        Assert.Equal(("42", "call_1"), (second[3].Text, second[3].ToolCallId));
    }

    [Fact]
    public async Task Si_offrono_solo_gli_strumenti_scelti_non_tutti_quelli_registrati()
    {
        _llm.Enqueue(FakeLlm.Says("ciao"));

        await CreateAgent(_add, new BrokenTool()).RunAsync(Question, Context, TestContext.Current.CancellationToken, offeredTools: [_add]);

        Assert.Equal(["add_numbers"], _llm.ToolsOffered.Single().Select(t => t.Name));
    }

    [Fact]
    public async Task Uno_strumento_registrato_ma_non_offerto_per_il_modello_non_esiste()
    {
        var broken = new BrokenTool();
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "broken", "{}")), FakeLlm.Says("Non posso"));

        var result = await CreateAgent(_add, broken).RunAsync(Question, Context, TestContext.Current.CancellationToken, offeredTools: [_add]);

        Assert.Equal([new ToolRun("broken", true)], result.ToolRuns);
        Assert.Contains("sconosciuto", _llm.Calls[1][3].Text); // non è stato nemmeno eseguito (altrimenti sarebbe "non è riuscito")
    }

    [Fact]
    public async Task Una_lista_vuota_di_strumenti_offerti_non_offre_niente()
    {
        _llm.Enqueue(FakeLlm.Says("ciao"));

        await CreateAgent(_add).RunAsync(Question, Context, TestContext.Current.CancellationToken, offeredTools: []);

        Assert.Empty(_llm.ToolsOffered.Single());
    }

    [Fact]
    public void Tools_elenca_tutti_gli_strumenti_registrati()
    {
        Assert.Equal(["add_numbers", "broken"], CreateAgent(_add, new BrokenTool()).Tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Il_chat_id_lo_decide_il_codice_non_il_modello()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":2}""")), FakeLlm.Says("Fa 3"));

        await RunAsync(CreateAgent(_add));

        Assert.Equal(ChatId, _add.LastContext!.Chat.ChatId); // quello della chat da cui arriva il messaggio
        Assert.Equal("m1", _add.LastContext.MessageId);
    }

    [Fact]
    public async Task Se_il_modello_prova_a_passare_un_chat_id_lo_strumento_non_gira_e_il_modello_riceve_un_errore()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":2,"chat_id":"999@g.us"}""")), FakeLlm.Says("Non ci riesco"));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal(0, _add.Runs);
        Assert.StartsWith("Errore:", _llm.Calls[1][3].Text); // il modello lo legge come testo e può spiegarlo
        Assert.Equal([new ToolRun("add_numbers", true)], result.ToolRuns);
    }

    [Fact]
    public async Task Uno_strumento_che_non_esiste_diventa_un_errore_come_testo()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "cancella_tutto", "{}")), FakeLlm.Says("Non posso"));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Non posso", result.Text);
        Assert.StartsWith("Errore:", _llm.Calls[1][3].Text);
        Assert.Equal([new ToolRun("cancella_tutto", true)], result.ToolRuns);
    }

    [Fact]
    public async Task Uno_strumento_che_si_rompe_non_abbatte_la_risposta()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "broken", "{}")), FakeLlm.Says("Mi dispiace, non ci sono riuscito"));

        var result = await RunAsync(CreateAgent(new BrokenTool()));

        Assert.Equal("Mi dispiace, non ci sono riuscito", result.Text);
        var toolMessage = _llm.Calls[1][3].Text;
        Assert.StartsWith("Errore:", toolMessage);
        Assert.DoesNotContain("DETTAGLIO-SEGRETO", toolMessage); // il dettaglio tecnico non va al modello (e quindi nemmeno in chat)
    }

    [Fact]
    public async Task Piu_strumenti_nello_stesso_giro_ricevono_ognuno_il_proprio_risultato_in_ordine()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":2}"""), ("c2", "add_numbers", """{"a":10,"b":20}""")), FakeLlm.Says("3 e 30"));

        var result = await RunAsync(CreateAgent(_add));

        var second = _llm.Calls[1];
        Assert.Equal(["c1", "c2"], second.Where(m => m.Role == LlmRole.Tool).Select(m => m.ToolCallId));
        Assert.Equal(["3", "30"], second.Where(m => m.Role == LlmRole.Tool).Select(m => m.Text));
        Assert.Equal(2, result.ToolRuns.Count);
    }

    [Fact]
    public async Task Oltre_5_strumenti_in_un_giro_gli_ultimi_ricevono_un_errore()
    {
        var calls = Enumerable.Range(1, 7).Select(i => ($"c{i}", "add_numbers", """{"a":1,"b":1}""")).ToArray();
        _llm.Enqueue(FakeLlm.AsksFor(calls), FakeLlm.Says("fatto"));

        await RunAsync(CreateAgent(_add));

        Assert.Equal(5, _add.Runs);
        var results = _llm.Calls[1].Where(m => m.Role == LlmRole.Tool).ToList();
        Assert.Equal(7, results.Count);       // ogni richiesta riceve comunque una risposta (il formato lo esige)
        Assert.StartsWith("Errore:", results[5].Text);
        Assert.StartsWith("Errore:", results[6].Text);
    }

    [Fact]
    public async Task Tre_giri_di_strumenti_vanno_bene()
    {
        _llm.Enqueue(
            FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":1}""")),
            FakeLlm.AsksFor(("c2", "add_numbers", """{"a":2,"b":2}""")),
            FakeLlm.AsksFor(("c3", "add_numbers", """{"a":3,"b":3}""")),
            FakeLlm.Says("finito"));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("finito", result.Text);
        Assert.Equal(3, _add.Runs);
        Assert.Equal(4, _llm.Calls.Count); // la domanda + una ripartenza per ogni giro
    }

    [Fact]
    public async Task Il_quarto_giro_e_un_errore_e_lo_strumento_non_gira_piu()
    {
        _llm.Enqueue(Enumerable.Range(1, 5).Select(i => FakeLlm.AsksFor(($"c{i}", "add_numbers", """{"a":1,"b":1}"""))).ToArray());

        var error = await Assert.ThrowsAsync<LlmException>(() => RunAsync(CreateAgent(_add)));

        Assert.Contains("giri", error.Message);
        Assert.Equal(3, _add.Runs);           // al massimo 3 giri di strumenti
        Assert.Equal(4, _llm.Calls.Count);    // e il modello non viene più richiamato
    }

    [Fact]
    public async Task Un_errore_del_modello_arriva_a_chi_chiama()
    {
        _llm.Error = new LlmException("LM Studio non risponde");

        await Assert.ThrowsAsync<LlmException>(() => RunAsync(CreateAgent(_add)));
    }

    [Fact]
    public async Task Se_chi_chiama_annulla_l_annullamento_passa_e_non_e_un_errore_dello_strumento()
    {
        _llm.Gate = new TaskCompletionSource(); // il modello resta bloccato
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAgent(_add).RunAsync(Question, Context, cancel.Token));
    }

    [Fact]
    public async Task Nel_log_chat_strumento_ed_esito_ma_mai_gli_argomenti_ne_i_risultati()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":2,"note":"NOTA-SEGRETA"}""")), FakeLlm.Says("ok"));

        await RunAsync(CreateAgent(_add));

        Assert.Contains(_log.Lines, line => line.Contains(ChatId) && line.Contains("add_numbers"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("SEGRETA"));
    }

    [Fact]
    public async Task Un_errore_di_uno_strumento_nel_log_non_porta_il_dettaglio_ma_solo_il_tipo()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "broken", "{}")), FakeLlm.Says("ok"));

        await RunAsync(CreateAgent(new BrokenTool()));

        Assert.Contains(_log.Lines, line => line.Contains("Strumento fallito") && line.Contains("InvalidOperationException"));
    }

    // ---------- conferme false: il modello dice di aver fatto un'azione senza chiamare lo strumento ----------

    [Fact]
    public async Task Una_conferma_vera_dopo_lo_strumento_non_fa_ripetere_niente()
    {
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":17,"b":25}""")), FakeLlm.Says("Ho sommato i numeri: fa 42"));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Ho sommato i numeri: fa 42", result.Text);
        Assert.Equal(2, _llm.Calls.Count);                    // niente secondo tentativo
        Assert.All(_llm.ThinkingUsed, thinking => Assert.False(thinking));
    }

    [Fact]
    public async Task Una_conferma_falsa_fa_un_secondo_tentativo_con_thinking_bozza_sbagliata_e_nota()
    {
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri, fa 42."), FakeLlm.Says("Non posso farlo con gli strumenti che ho."));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Non posso farlo con gli strumenti che ho.", result.Text);
        Assert.Equal([false, true], _llm.ThinkingUsed);                              // il secondo tentativo accende il thinking
        var second = _llm.Calls[1];
        Assert.Equal([LlmRole.System, LlmRole.User, LlmRole.Assistant, LlmRole.User], second.Select(m => m.Role));
        Assert.Equal("Ho sommato i numeri, fa 42.", second[2].Text);                 // la risposta sbagliata, mostrata al modello
        Assert.Contains("NON è stata fatta", second[3].Text);                        // e la nota di correzione
    }

    [Fact]
    public async Task Il_secondo_tentativo_e_la_conferma_falsa_si_contano_per_la_dashboard()
    {
        var stats = new RuntimeStats();
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri, fa 42."), FakeLlm.Says("Non posso farlo con gli strumenti che ho."));
        await new Agent(_llm, [_add], _log, stats).RunAsync(Question, Context, TestContext.Current.CancellationToken);
        Assert.Equal((1, 0), (stats.Snapshot().SecondAttempts, stats.Snapshot().FalseConfirmations)); // il secondo tentativo ha corretto: nessuna conferma falsa «finale»

        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri, fa 42."), FakeLlm.Says("Ho sommato i numeri, fa 42, giuro."));
        await Assert.ThrowsAnyAsync<Exception>(() => new Agent(_llm, [_add], _log, stats).RunAsync(Question, Context, TestContext.Current.CancellationToken));
        Assert.Equal((2, 1), (stats.Snapshot().SecondAttempts, stats.Snapshot().FalseConfirmations)); // anche il secondo tentativo mente: ci si arrende
    }

    [Fact]
    public async Task Gli_strumenti_eseguiti_e_quelli_che_falliscono_si_contano_per_nome()
    {
        var stats = new RuntimeStats();
        _llm.Enqueue(FakeLlm.AsksFor(("c1", "add_numbers", """{"a":1,"b":2}"""), ("c2", "broken", "{}")), FakeLlm.Says("Fatto, ecco."));

        await new Agent(_llm, [_add, new BrokenTool()], _log, stats).RunAsync(Question, Context, TestContext.Current.CancellationToken);

        Assert.Equal(new ToolCount(1, 0), stats.Snapshot().Tools["add_numbers"]);
        Assert.Equal(new ToolCount(1, 1), stats.Snapshot().Tools["broken"]); // lo strumento rotto è registrato come errore
    }

    [Fact]
    public async Task Il_secondo_tentativo_offre_tutti_gli_strumenti_anche_quelli_non_scelti()
    {
        var broken = new BrokenTool();
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri."), FakeLlm.Says("Mi dispiace, non ci riesco."));

        await CreateAgent(_add, broken).RunAsync(Question, Context, TestContext.Current.CancellationToken, offeredTools: []);

        Assert.Empty(_llm.ToolsOffered[0]);                                           // il primo tentativo: nessuno strumento scelto
        Assert.Equal(["add_numbers", "broken"], _llm.ToolsOffered[1].Select(t => t.Name)); // il secondo: tutti
    }

    [Fact]
    public async Task Il_secondo_tentativo_usa_le_istruzioni_per_tutti_gli_strumenti_se_ci_sono()
    {
        var retrySystem = new LlmMessage(LlmRole.System, "regole di TUTTI gli strumenti");
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri."), FakeLlm.Says("Non posso."));

        await CreateAgent(_add).RunAsync(Question, Context, TestContext.Current.CancellationToken, offeredTools: [], retrySystem: retrySystem);

        Assert.Equal("regole", _llm.Calls[0][0].Text);                                // il primo tentativo: le istruzioni di prima
        Assert.Equal("regole di TUTTI gli strumenti", _llm.Calls[1][0].Text);         // il secondo: quelle complete
    }

    [Fact]
    public async Task Se_al_secondo_tentativo_il_modello_chiama_lo_strumento_la_risposta_e_buona()
    {
        _llm.Enqueue(
            FakeLlm.Says("Ho sommato i numeri, fa 42."),
            FakeLlm.AsksFor(("c1", "add_numbers", """{"a":17,"b":25}""")),
            FakeLlm.Says("Ho sommato i numeri: fa 42."));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Ho sommato i numeri: fa 42.", result.Text);
        Assert.Equal([new ToolRun("add_numbers", false)], result.ToolRuns);
        Assert.Equal(1, _add.Runs);                                                   // lo strumento gira DAVVERO, una volta
    }

    [Fact]
    public async Task Due_bugie_di_fila_sono_un_errore_e_non_si_riprova_una_terza_volta()
    {
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri."), FakeLlm.Says("Sì, ho sommato i numeri, fa 42."));

        var error = await Assert.ThrowsAsync<LlmException>(() => RunAsync(CreateAgent(_add)));

        Assert.Contains("azioni", error.Message);
        Assert.Null(error.UserMessage);               // lo strumento non ha un messaggio suo: in chat andrà la frase di cortesia della chat
        Assert.Equal(2, _llm.Calls.Count);
        Assert.Equal(0, _add.Runs);
    }

    [Fact]
    public async Task Se_lo_strumento_ha_un_messaggio_suo_l_errore_lo_porta_con_se()
    {
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri."), FakeLlm.Says("Sì, ho sommato i numeri, fa 42."));

        var error = await Assert.ThrowsAsync<LlmException>(() => RunAsync(CreateAgent(new AddTool("Non sono riuscito a sommare: riprova."))));

        Assert.Equal("Non sono riuscito a sommare: riprova.", error.UserMessage);
    }

    [Fact]
    public async Task Dire_di_aver_fatto_dopo_un_errore_dello_strumento_e_una_conferma_falsa()
    {
        _llm.Enqueue(
            FakeLlm.AsksFor(("c1", "add_numbers", """{"a":"tanti","b":1}""")),   // argomenti sbagliati: lo strumento dà errore
            FakeLlm.Says("Ho sommato i numeri."),                                 // ...ma il modello dice di averlo fatto
            FakeLlm.Says("Mi dispiace, non sono riuscito a sommarli."));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal("Mi dispiace, non sono riuscito a sommarli.", result.Text);
        Assert.Equal(3, _llm.Calls.Count);
        Assert.Equal(0, _add.Runs);
    }

    [Theory]
    [InlineData("Non posso sommare numeri.")]
    [InlineData("Quando mi dai i numeri ti avviso.")]       // promessa condizionata
    [InlineData("Vuoi che sommi i numeri?")]
    public async Task Rifiuti_promesse_condizionate_e_domande_non_fanno_ripetere_niente(string answer)
    {
        _llm.Enqueue(FakeLlm.Says(answer));

        var result = await RunAsync(CreateAgent(_add));

        Assert.Equal(answer, result.Text);
        Assert.Single(_llm.Calls);
    }

    [Fact]
    public async Task Un_riassunto_non_e_una_conferma_falsa_perche_summarize_chat_non_ha_frasi_da_controllare()
    {
        _llm.Enqueue(FakeLlm.Says("Ho riassunto i messaggi della chat: si parlava di pizza."));

        var result = await RunAsync(CreateAgent(new SummarizeTool(null!)));

        Assert.Single(_llm.Calls);
        Assert.Contains("pizza", result.Text);
    }

    [Fact]
    public async Task Nel_log_la_conferma_falsa_porta_chat_e_strumento_ma_mai_il_testo()
    {
        _llm.Enqueue(FakeLlm.Says("Ho sommato i numeri: SEGRETO-42."), FakeLlm.Says("Non posso."));

        await RunAsync(CreateAgent(_add));

        Assert.Contains(_log.Lines, line => line.Contains("Conferma falsa") && line.Contains(ChatId) && line.Contains("add_numbers"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("SEGRETO"));
    }

    // ---- prova ESPLICITA con LM Studio VERO: l'Agent da solo, con uno strumento, a thinking spento ----
    //   dotnet test -- --explicit only --filter-class "*AgentTests"
    [Fact(Explicit = true)]
    public async Task Il_modello_vero_usa_lo_strumento_e_risponde_con_il_risultato()
    {
        var model = Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";
        var options = Options.Create(new LmStudioSettings { Model = model });
        var real = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
        var agent = new Agent(real, [_add], NullLogger<Agent>.Instance);

        var result = await agent.RunAsync(
            [new LlmMessage(LlmRole.System, "Sei un assistente. Per fare le somme usa SEMPRE lo strumento add_numbers, non calcolare a mente."),
             new LlmMessage(LlmRole.User, "Quanto fa 17 più 25?")],
            Context, TestContext.Current.CancellationToken);

        Assert.Contains("42", result.Text);
        Assert.Contains(result.ToolRuns, run => run is { Name: "add_numbers", IsError: false });
    }

    /// <summary>Un modello che alla PRIMA chiamata dice una bugia (scritta dal test) e poi inoltra le chiamate al modello vero: prova il secondo tentativo.</summary>
    private sealed class LyingFirstLlm(ILlm real) : ILlm
    {
        private int _calls;

        public Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default, IReadOnlyList<LlmTool>? tools = null) =>
            _calls++ == 0
                ? Task.FromResult(new LlmReply("Ho sommato i numeri: fa 42.", 1, TimeSpan.Zero))
                : real.CompleteAsync(messages, thinking, cancellation, tools);
    }

    // dotnet test -- --explicit only --filter-class "*AgentTests"
    [Fact(Explicit = true)]
    public async Task Il_modello_vero_dopo_una_conferma_falsa_al_secondo_tentativo_chiama_lo_strumento()
    {
        var model = Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";
        var options = Options.Create(new LmStudioSettings { Model = model });
        var real = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
        var agent = new Agent(new LyingFirstLlm(real), [_add], NullLogger<Agent>.Instance);

        var result = await agent.RunAsync(
            [new LlmMessage(LlmRole.System, "Sei un assistente. Per fare le somme usa SEMPRE lo strumento add_numbers, non calcolare a mente."),
             new LlmMessage(LlmRole.User, "Quanto fa 17 più 25?")],
            Context, TestContext.Current.CancellationToken, offeredTools: []); // al primo tentativo nessuno strumento, e il "modello" mente

        Assert.Equal(1, _add.Runs);                                                       // al secondo tentativo lo strumento è stato chiamato davvero
        Assert.Contains(result.ToolRuns, run => run is { Name: "add_numbers", IsError: false });
        Assert.Contains("42", result.Text);
    }
}
