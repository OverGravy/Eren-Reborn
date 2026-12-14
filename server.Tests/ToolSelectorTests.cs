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

    // ---------- gli strumenti veri hanno le loro regole in tool_rules.txt ----------

    [Fact]
    public void Ogni_strumento_vero_ha_le_regole_piene_e_brevi_in_tool_rules_txt()
    {
        var prompts = new Prompts();
        var chat = new Chat { ChatId = "1@g.us", Kind = "group", ReplyMode = "name", BotName = "Eren", SystemPrompt = "x", ErrorReply = "e", ReminderLeadMinutes = 30 };
        ITool[] realTools = [Summarize, new CreateReminderTool(null!, null!, TimeProvider.System)]; // quando si aggiunge uno strumento vero, va aggiunto qui

        foreach (var tool in realTools)
            foreach (var strong in new[] { true, false })
                prompts.Build(chat, [new RecentMessage("Anna", "ciao", false, 0)], DateTimeOffset.UtcNow, [new SelectedTool(tool, strong)]); // se manca la sezione, lancia
    }
}
