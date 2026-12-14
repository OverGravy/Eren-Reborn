// Test di Tool<TArgs> e dello schema: gli argomenti che scrive il modello sono dati NON FIDATI e si controllano prima di eseguire qualsiasi cosa.

using System.Text.Json;
using Eren.Server.Tools;

namespace Eren.Server.Tests;

public class ToolTests
{
    private static readonly Chat TestChat = new()
    {
        ChatId = "120363000000000001@g.us",
        Kind = "group",
        ReplyMode = "name",
        BotName = "Eren",
        SystemPrompt = "x",
        ErrorReply = "Errore.",
        ReminderLeadMinutes = 30,
    };

    private static readonly ToolContext Context = new(TestChat, "m1");

    // ---------- lo schema che vede il modello ----------

    private static JsonElement Schema()
    {
        var document = JsonDocument.Parse(new AddTool().ParametersSchema);
        return document.RootElement.Clone();
    }

    [Fact]
    public void Lo_schema_e_un_oggetto_con_i_nomi_dei_campi_in_snake_case()
    {
        var schema = Schema();

        Assert.Equal("object", schema.GetProperty("type").GetString()); // solo "object": LM Studio rifiuta ["object","null"]
        Assert.Equal(["a", "b", "note"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Lo_schema_dice_quali_campi_sono_obbligatori_e_vieta_i_campi_in_piu()
    {
        var schema = Schema();

        Assert.Equal(["a", "b"], schema.GetProperty("required").EnumerateArray().Select(x => x.GetString())); // "note" è facoltativa
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public void Descrizioni_e_limiti_del_record_finiscono_nello_schema()
    {
        var properties = Schema().GetProperty("properties");

        Assert.Equal("Primo numero", properties.GetProperty("a").GetProperty("description").GetString());
        Assert.Equal(-1000, properties.GetProperty("a").GetProperty("minimum").GetDouble());
        Assert.Equal(1000, properties.GetProperty("a").GetProperty("maximum").GetDouble());
        Assert.Equal(20, properties.GetProperty("note").GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public void Il_chat_id_non_esiste_nello_schema()
    {
        Assert.DoesNotContain("chat_id", new AddTool().ParametersSchema);
    }

    // ---------- gli argomenti validi ----------

    [Fact]
    public async Task Con_argomenti_validi_lo_strumento_gira_con_il_contesto_deciso_dal_codice()
    {
        var tool = new AddTool();

        var result = await tool.ExecuteAsync(Context, """{"a":17,"b":25}""", TestContext.Current.CancellationToken);

        Assert.Equal(ToolResult.Ok("42"), result);
        Assert.Equal(1, tool.Runs);
        Assert.Equal(("120363000000000001@g.us", "m1"), (tool.LastContext!.Chat.ChatId, tool.LastContext.MessageId)); // la chat la mette il codice
    }

    [Fact]
    public async Task I_campi_facoltativi_si_possono_omettere_o_dare()
    {
        var tool = new AddTool();

        Assert.False((await tool.ExecuteAsync(Context, """{"a":1,"b":2}""", TestContext.Current.CancellationToken)).IsError);
        Assert.False((await tool.ExecuteAsync(Context, """{"a":1,"b":2,"note":"ok"}""", TestContext.Current.CancellationToken)).IsError);
        Assert.Equal(2, tool.Runs);
    }

    // ---------- gli argomenti sbagliati: errore come testo, lo strumento NON gira ----------

    [Theory]
    [InlineData("""{"a":17}""")]                                  // manca un campo obbligatorio
    [InlineData("""{"a":"diciassette","b":1}""")]                 // tipo sbagliato
    [InlineData("""{"a":17,"b":25,"chat_id":"999@g.us"}""")]      // il modello prova a passare un chat_id: non esiste
    [InlineData("""{"a":5000,"b":1}""")]                          // fuori dal [Range]
    [InlineData("""{"a":1,"b":2,"note":"una nota decisamente troppo lunga"}""")] // oltre [StringLength]
    [InlineData("non è JSON")]
    [InlineData("""{"a":1,"b":2""")]                              // JSON troncato
    [InlineData("[1,2]")]                                         // un array invece di un oggetto
    [InlineData("null")]
    [InlineData("")]                                              // nessun argomento: mancano i campi obbligatori
    public async Task Argomenti_sbagliati_danno_un_errore_come_testo_e_lo_strumento_non_gira(string argumentsJson)
    {
        var tool = new AddTool();

        var result = await tool.ExecuteAsync(Context, argumentsJson, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.StartsWith("Errore:", result.Text);
        Assert.Equal(0, tool.Runs);
    }

    [Fact]
    public async Task L_errore_non_ripete_i_valori_scritti_dal_modello_e_resta_breve()
    {
        var tool = new AddTool();

        var result = await tool.ExecuteAsync(Context, """{"a":"VALORE-SEGRETO","b":1}""", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("VALORE-SEGRETO", result.Text);
        Assert.True(result.Text.Length < 260, $"lunghezza {result.Text.Length}");
    }
}
