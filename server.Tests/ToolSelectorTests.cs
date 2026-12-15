// Test di ToolSelector: la scelta degli strumenti da offrire è una funzione PURA (testo -> strumenti), quindi si prova con tabelle di frasi:
// niente modello, niente database. Un errore qui sembra un errore del modello (non chiama lo strumento): per questo si prova bene.

using Eren.Server.Tools;

namespace Eren.Server.Tests;

public class ToolSelectorTests
{
    private static readonly SummarizeTool Summarize = new(null!); // la selezione non esegue niente: il database non serve

    private static (string Name, bool Strong)[] Select(string message, params ITool[] tools) =>
        ToolSelector.Select(message, tools).Select(t => (t.Tool.Name, t.Strong)).ToArray();

    // ---------- normalizzazione ----------

    [Theory]
    [InlineData("L'ultima ORA, è passata!", "l ultima ora e passata")]
    [InlineData("  Così   tanti   spazi ", "cosi tanti spazi")]
    [InlineData("Perché? Più o meno...", "perche piu o meno")]
    [InlineData("", "")]
    public void La_normalizzazione_toglie_maiuscole_accenti_e_punteggiatura(string text, string expected)
    {
        Assert.Equal(expected, ToolSelector.Normalize(text));
    }

    // ---------- segnali forti, deboli, nessuno (summarize_chat) ----------

    [Theory]
    [InlineData("riassumi l'ultima ora", true)]
    [InlineData("Eren, riassumimi la giornata", true)]
    [InlineData("RIASSUMI!!!", true)]
    [InlineData("mi fai un riassunto?", true)]
    [InlineData("un recap di ieri sera", true)]
    [InlineData("cosa mi sono perso?", true)]
    [InlineData("di cosa avete parlato stamattina?", true)]
    [InlineData("cos'è successo? cosa è successo oggi", true)]
    public void Le_richieste_chiare_di_riassunto_sono_un_segnale_forte(string message, bool strong)
    {
        Assert.Equal([("summarize_chat", strong)], Select(message, Summarize));
    }

    [Theory]
    [InlineData("che giorno è oggi?")]
    [InlineData("ieri sono stato al mare")]
    [InlineData("com'è andata nelle ultime ore")]
    [InlineData("te l'ho scritto due ore fa")]
    [InlineData("questa settimana piove?")]
    public void Le_parole_che_potrebbero_c_entrare_sono_un_segnale_debole(string message)
    {
        Assert.Equal([("summarize_chat", false)], Select(message, Summarize));
    }

    [Theory]
    [InlineData("ciao come stai?")]
    [InlineData("quanto fa 17 + 25?")]
    [InlineData("traduci questa frase in inglese")]
    [InlineData("pieri e fieri")]       // "ieri" dentro una parola non conta: si guarda l'inizio delle parole
    [InlineData("")]
    public void Senza_segnali_nessuno_strumento(string message)
    {
        Assert.Empty(Select(message, Summarize));
    }

    [Fact]
    public void Un_segnale_forte_vince_su_uno_debole_nello_stesso_messaggio()
    {
        Assert.Equal([("summarize_chat", true)], Select("riassumi cosa è successo ieri", Summarize));
    }

    // ---------- più strumenti, effetti ----------

    private sealed class FakeTool(string name, ToolEffect effect, string[] strong, string[] weak) : ITool
    {
        public string Name => name;
        public string Description => "finto";
        public string ParametersSchema => """{"type":"object","properties":{}}""";
        public ToolSignals Signals { get; } = new(strong, weak, effect);
        public ToolClaims Claims => ToolClaims.None;
        public Task<ToolResult> ExecuteAsync(ToolContext context, string argumentsJson, CancellationToken cancellation) => Task.FromResult(ToolResult.Ok("ok"));
    }

    private static readonly FakeTool Create = new("crea", ToolEffect.Write, strong: ["ricordami"], weak: ["domani"]);
    private static readonly FakeTool Cancel = new("annulla", ToolEffect.Destroy, strong: ["annulla"], weak: ["promemoria", "domani"]);

    [Fact]
    public void Uno_strumento_che_toglie_qualcosa_non_si_offre_mai_con_un_segnale_debole()
    {
        Assert.Equal([("crea", false)], Select("domani cosa faccio?", Create, Cancel)); // "domani" è debole per entrambi, ma annulla è Destroy
        Assert.Empty(Select("che promemoria ho?", Cancel));
    }

    [Fact]
    public void Uno_strumento_che_toglie_qualcosa_si_offre_con_un_segnale_forte_nel_messaggio()
    {
        Assert.Equal([("annulla", true)], Select("annulla il promemoria", Cancel));
    }

    [Fact]
    public void Gli_strumenti_scelti_restano_nell_ordine_di_registrazione()
    {
        Assert.Equal([("crea", true), ("annulla", true)], Select("ricordami domani e poi annulla", Create, Cancel));
        Assert.Equal([("annulla", true), ("crea", true)], Select("ricordami domani e poi annulla", Cancel, Create));
    }

    [Fact]
    public void Ognuno_decide_per_se()
    {
        Assert.Equal([("crea", true)], Select("ricordami la pizza", Create, Cancel, Summarize));
        Assert.Equal([("summarize_chat", true)], Select("riassumi", Create, Cancel, Summarize));
        Assert.Empty(Select("ciao", Create, Cancel, Summarize));
    }

    // ---------- conferme brevi: la risposta a una domanda del bot è STATO DELLA CONVERSAZIONE ----------

    private const string Question = "Vuoi che annulli il promemoria della cena?";
    private static RecentMessage FromUser(string text, long at) => new("Anna", text, FromBot: false, at);
    private static RecentMessage FromBot(string text, long at) => new("Eren", text, FromBot: true, at);

    private static readonly CancelReminderTool RealCancel = new(null!, null!);
    private static readonly CreateReminderTool CreateReal = new(null!, null!, TimeProvider.System);

    [Theory]
    [InlineData("sì")]
    [InlineData("Si!")]
    [InlineData("ok")]
    [InlineData("va bene")]
    [InlineData("certo, grazie")]
    [InlineData("confermo")]
    [InlineData("quello della cena")]
    [InlineData("il secondo")]
    [InlineData("tutti")]
    [InlineData("sì, annulla pure")]
    [InlineData("👍 sì")]
    public void Una_risposta_breve_a_una_domanda_del_bot_porta_con_se_la_domanda(string reply)
    {
        Assert.Equal(Question, ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser(reply, 1010)]));
    }

    [Theory]
    [InlineData("no")]
    [InlineData("No grazie")]
    [InlineData("non adesso")]
    [InlineData("niente, lascia stare")]
    [InlineData("mai")]
    public void Un_rifiuto_non_e_una_conferma(string reply)
    {
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser(reply, 1010)]));
    }

    [Fact]
    public void Una_risposta_lunga_ha_i_suoi_segnali_e_non_e_una_risposta_breve()
    {
        var reply = "sì però sposta la cena di sabato alle otto e mezza";   // 10 parole

        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser(reply, 1010)]));
    }

    [Fact]
    public void Un_messaggio_senza_parole_come_una_sola_emoji_non_conta()
    {
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser("👍", 1010)]));
    }

    [Fact]
    public void La_domanda_deve_essere_del_bot_con_un_punto_interrogativo_e_subito_prima()
    {
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromUser("Annullo il promemoria?", 1000), FromUser("sì", 1010)]));        // la domanda non è del bot
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot("Ho annullato il promemoria della cena.", 1000), FromUser("sì", 1010)])); // non è una domanda
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser("boh", 1005), FromUser("sì", 1010)]));          // c'è un altro messaggio in mezzo (gruppi)
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromUser("ciao", 1000), FromBot(Question, 1010)]));                          // l'ultimo è del bot
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromUser("sì", 1010)]));                                                      // un solo messaggio
        Assert.Null(ToolSelector.QuestionBeingAnswered([]));
    }

    [Fact]
    public void Una_domanda_di_piu_di_15_minuti_fa_non_vale_piu()
    {
        Assert.NotNull(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser("sì", 1000 + 15 * 60)]));
        Assert.Null(ToolSelector.QuestionBeingAnswered([FromBot(Question, 1000), FromUser("sì", 1000 + 15 * 60 + 1)]));
    }

    [Fact]
    public void Un_si_da_solo_non_offre_nessuno_strumento_ma_dopo_la_domanda_si_offrono_quelli_della_domanda()
    {
        Assert.Empty(ToolSelector.Select("sì", [RealCancel, CreateReal]));

        var selected = ToolSelector.Select("sì", [RealCancel, CreateReal], Question);

        Assert.Equal([("cancel_reminder", true), ("create_reminder", true)], selected.Select(t => (t.Tool.Name, t.Strong)));
    }

    [Fact]
    public void Anche_lo_strumento_che_toglie_si_offre_con_il_segnale_forte_della_domanda_confermata()
    {
        var selected = ToolSelector.Select("quello della cena", [RealCancel], "Quale promemoria annullo: la cena o la chiamata con Luca?");

        Assert.Equal([("cancel_reminder", true)], selected.Select(t => (t.Tool.Name, t.Strong)));
    }

    [Fact]
    public void Una_domanda_che_non_parla_di_strumenti_non_ne_offre()
    {
        Assert.Empty(ToolSelector.Select("sì", [RealCancel, CreateReal, Summarize], "Come stai? Tutto bene?"));
    }

    [Fact]
    public void Un_riassunto_proposto_dal_bot_e_confermato_con_un_si()
    {
        var selected = ToolSelector.Select("sì grazie", [Summarize], "Vuoi che ti faccia un riassunto dell'ultima ora?");

        Assert.Equal([("summarize_chat", true)], selected.Select(t => (t.Tool.Name, t.Strong)));
    }

    // ---------- gli strumenti veri hanno le loro regole in tool_rules.txt ----------

    [Fact]
    public void Ogni_strumento_vero_ha_le_regole_piene_e_brevi_in_tool_rules_txt()
    {
        var prompts = new Prompts();
        var chat = new Chat { ChatId = "1@g.us", Kind = "group", ReplyMode = "name", BotName = "Eren", SystemPrompt = "x", ErrorReply = "e", ReminderLeadMinutes = 30 };
        ITool[] realTools = [Summarize, new CreateReminderTool(null!, null!, TimeProvider.System), new CancelReminderTool(null!, null!)]; // quando si aggiunge uno strumento vero, va aggiunto qui

        foreach (var tool in realTools)
            foreach (var strong in new[] { true, false })
                prompts.Build(chat, [new RecentMessage("Anna", "ciao", false, 0)], DateTimeOffset.UtcNow, [new SelectedTool(tool, strong)]); // se manca la sezione, lancia
    }
}
