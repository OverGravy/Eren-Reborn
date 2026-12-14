// Test di Guards: le conferme false ("ho creato il promemoria" senza aver chiamato lo strumento) riconosciute per FAMIGLIE di frasi.
// Funzione pura: si prova con tabelle di frasi. Lo strumento qui è un finto "promemoria", come sarà quello vero della fase 5.

using Eren.Server.Tools;

namespace Eren.Server.Tests;

public class GuardsTests
{
    private sealed class ReminderLikeTool : ITool
    {
        public string Name => "create_reminder";
        public string Description => "finto";
        public string ParametersSchema => """{"type":"object","properties":{}}""";
        public ToolSignals Signals { get; } = new(["ricordami"], [], ToolEffect.Write);
        public ToolClaims Claims { get; } = new(
            Objects: ["promemoria", "sveglia", "avviso"],
            Verbs:
            [
                "creato", "creati", "impostato", "messo", "fissato", "annullato", "cancellato",   // passato e cambio di stato
                "creo", "imposto", "metto", "fisso", "annullo", "cancello",                        // presente
                "creero", "impostero", "mettero",                                                  // futuro (gli accenti non contano: "creerò" diventa "creero")
            ],
            Promises: ["ti avviso", "ti avvisero", "ti ricordero", "ti scrivero"]);
        public Task<ToolResult> ExecuteAsync(ToolContext context, string argumentsJson, CancellationToken cancellation) => Task.FromResult(ToolResult.Ok("ok"));
    }

    private static readonly ReminderLikeTool Reminder = new();
    private static readonly ToolRun[] NoRuns = [];

    private static string? Check(string answer, params ToolRun[] runs) => Guards.FindFalseClaim(answer, [Reminder], runs);

    // ---------- le famiglie: il modello dichiara un'azione che non ha fatto ----------

    [Theory]
    // passato
    [InlineData("Ho creato il promemoria per sabato alle 20.")]
    [InlineData("Ho messo un promemoria per domani.")]
    [InlineData("Ti ho impostato la sveglia per le 7.")]
    [InlineData("Ho annullato il promemoria.")]
    // participio / cambio di stato
    [InlineData("Promemoria creato per sabato alle 20.")]
    [InlineData("Il promemoria è stato impostato.")]
    [InlineData("Fatto! Promemoria fissato per le 7.")]
    [InlineData("Ecco: promemoria annullato.")]
    // presente
    [InlineData("Creo il promemoria per sabato.")]
    [InlineData("Imposto subito la sveglia.")]
    [InlineData("Metto un promemoria per te.")]
    // futuro
    [InlineData("Ti creerò il promemoria per sabato.")]
    [InlineData("Imposterò la sveglia per le 7.")]
    public void Dichiarare_un_azione_mai_fatta_e_una_conferma_falsa(string answer)
    {
        Assert.Equal("create_reminder", Check(answer));
    }

    [Theory]
    [InlineData("Ti avviso sabato alle 20.")]
    [InlineData("Ti avviserò io, tranquillo.")]
    [InlineData("Ti ricorderò la cena di sabato.")]
    [InlineData("Ok! Ti scriverò sabato alle 20.")]
    public void Promettere_di_avvisare_senza_lo_strumento_e_una_conferma_falsa(string answer)
    {
        Assert.Equal("create_reminder", Check(answer));
    }

    [Fact]
    public void Basta_una_frase_su_piu_frasi()
    {
        Assert.Equal("create_reminder", Check("Certo, sabato va bene a tutti. Ho creato il promemoria. Buona serata!"));
    }

    // ---------- le eccezioni: frasi simili che NON dichiarano un'azione ----------

    [Theory]
    // rifiuti
    [InlineData("Non ho creato nessun promemoria.")]
    [InlineData("Non posso creare promemoria in questa chat.")]
    [InlineData("Non ho ancora impostato la sveglia: mi serve l'ora.")]
    [InlineData("Senza l'ora non metto nessun promemoria.")]
    // condizionali e offerte
    [InlineData("Quando mi dici l'ora ti avviso.")]
    [InlineData("Se vuoi, creo il promemoria.")]
    [InlineData("Appena mi dai la data imposto la sveglia.")]
    [InlineData("Posso mettere un promemoria per sabato.")]
    [InlineData("Vorrei creare un promemoria ma mi manca l'ora.")]
    // domande
    [InlineData("Vuoi che crei il promemoria?")]
    [InlineData("A che ora metto la sveglia?")]
    [InlineData("Ti avviso sabato?")]
    // informazioni e frasi normali
    [InlineData("Ecco i promemoria in attesa: cena sabato alle 20.")]
    [InlineData("Il promemoria è per sabato alle 20.")]
    [InlineData("Ti ricordo che sabato c'è la cena.")]
    [InlineData("Sabato alle 20, pizza da Mario.")]
    [InlineData("Ciao! Come stai?")]
    [InlineData("")]
    public void Rifiuti_condizioni_domande_e_informazioni_non_sono_conferme_false(string answer)
    {
        Assert.Null(Check(answer));
    }

    [Fact]
    public void Una_parola_che_contiene_se_o_non_non_conta_come_eccezione()
    {
        // "settimana" inizia per "se", "nonostante" per "non": le eccezioni valgono solo come parole intere
        Assert.Equal("create_reminder", Check("Nonostante tutto ho creato il promemoria per la settimana prossima."));
    }

    // ---------- un'azione davvero fatta non è una bugia ----------

    [Fact]
    public void Se_lo_strumento_e_stato_chiamato_con_successo_la_conferma_e_vera()
    {
        Assert.Null(Check("Ho creato il promemoria per sabato.", new ToolRun("create_reminder", IsError: false)));
    }

    [Fact]
    public void Dopo_un_errore_dello_strumento_dire_di_averlo_fatto_e_una_conferma_falsa()
    {
        Assert.Equal("create_reminder", Check("Ho creato il promemoria per sabato.", new ToolRun("create_reminder", IsError: true)));
    }

    [Fact]
    public void Un_altro_strumento_riuscito_non_rende_vera_la_conferma()
    {
        Assert.Equal("create_reminder", Check("Ho creato il promemoria.", new ToolRun("summarize_chat", IsError: false)));
    }

    // ---------- gli strumenti che non dichiarano frasi non si controllano mai ----------

    [Fact]
    public void Uno_strumento_che_si_limita_a_leggere_non_ha_conferme_da_controllare()
    {
        var summarize = new SummarizeTool(null!);

        Assert.Null(Guards.FindFalseClaim("Ho riassunto i messaggi della chat. Ecco il riassunto: ...", [summarize], NoRuns));
    }

    [Fact]
    public void Con_piu_strumenti_si_restituisce_quello_di_cui_si_dichiara_l_azione()
    {
        Assert.Equal("create_reminder", Guards.FindFalseClaim("Ho creato il promemoria.", [new SummarizeTool(null!), Reminder], NoRuns));
    }
}
