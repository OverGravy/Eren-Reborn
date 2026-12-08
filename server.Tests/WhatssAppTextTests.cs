// Test di WhatsAppText: markdown del modello -> formato di WhatsApp.

namespace Eren.Server.Tests;

public class WhatsAppTextTests
{
    [Theory]
    [InlineData("**ciao**", "*ciao*")]                                  // grassetto doppio -> singolo
    [InlineData("è **molto** importante e **anche questo**", "è *molto* importante e *anche questo*")]
    [InlineData("***forte***", "*forte*")]
    [InlineData("__sottolineato__", "*sottolineato*")]
    [InlineData("già *giusto* così", "già *giusto* così")]             // il grassetto di WhatsApp non si tocca
    [InlineData("~~sbagliato~~", "~sbagliato~")]
    [InlineData("usa `dotnet test` per provare", "usa dotnet test per provare")]
    [InlineData("2 * 3 = 6", "2 * 3 = 6")]                              // un asterisco in mezzo a una frase resta
    [InlineData("ciao a tutti 👋", "ciao a tutti 👋")]
    public void Formattazione_in_riga(string input, string expected) =>
        Assert.Equal(expected, WhatsAppText.Clean(input));

    [Theory]
    [InlineData("* uno\n* due", "- uno\n- due")]
    [InlineData("+ uno\n+ due", "- uno\n- due")]
    [InlineData("• uno\n• due", "- uno\n- due")]
    [InlineData("- uno\n  - annidato", "- uno\n- annidato")]            // WhatsApp non ha livelli: si appiattisce
    [InlineData("* **Mela**: rossa", "- *Mela*: rossa")]                // lista + grassetto insieme
    [InlineData("1. primo\n2. secondo", "1. primo\n2. secondo")]        // le liste numerate vanno già bene
    public void Liste(string input, string expected) =>
        Assert.Equal(expected, WhatsAppText.Clean(input));

    [Theory]
    [InlineData("# Titolo", "*Titolo*")]
    [InlineData("### Titolo piccolo ###", "*Titolo piccolo*")]
    [InlineData("## **Già forte**", "*Già forte*")]
    [InlineData("testo\n---\naltro testo", "testo\n\naltro testo")]
    public void Titoli_e_linee(string input, string expected) =>
        Assert.Equal(expected, WhatsAppText.Clean(input));

    [Fact]
    public void Link_markdown_diventano_testo_e_indirizzo()
    {
        Assert.Equal("la guida (https://example.com/a)", WhatsAppText.Clean("[la guida](https://example.com/a)"));
        Assert.Equal("https://example.com", WhatsAppText.Clean("[https://example.com](https://example.com)"));
    }

    [Fact]
    public void Tabelle_diventano_righe_semplici()
    {
        var table = "| Nome | Età |\n|---|---|\n| Anna | 30 |\n| Luca | 25 |";

        Assert.Equal("Nome - Età\nAnna - 30\nLuca - 25", WhatsAppText.Clean(table));
    }

    [Fact]
    public void Blocchi_di_codice_perdono_le_recinzioni_ma_il_codice_non_si_tocca()
    {
        var input = "Ecco:\n```csharp\nvar x = 2 * 3;\n* non è una lista\n**non è grassetto**\n```\nFatto.";

        Assert.Equal("Ecco:\nvar x = 2 * 3;\n* non è una lista\n**non è grassetto**\nFatto.", WhatsAppText.Clean(input));
    }

    [Fact]
    public void Righe_vuote_di_fila_si_riducono_e_i_bordi_si_puliscono()
    {
        Assert.Equal("uno\n\ndue", WhatsAppText.Clean("\n\n  uno  \n\n\n\n\ndue\n\n"));
        Assert.Equal("a\nb", WhatsAppText.Clean("a\r\nb"));
    }

    [Fact]
    public void Un_testo_vuoto_resta_vuoto() => Assert.Equal("", WhatsAppText.Clean("  \n "));

    [Fact]
    public void Pulire_due_volte_da_lo_stesso_risultato()
    {
        var input = "# Titolo\n\n**Ciao** a *tutti*\n\n* uno\n* due\n\n[link](https://example.com)\n\n```\ncodice\n```";

        var once = WhatsAppText.Clean(input);

        Assert.Equal(once, WhatsAppText.Clean(once));
    }
}