// Gli strumenti che il modello può CHIEDERE di usare. Qui sta tutto ciò che hanno in comune:
// - ITool: ciò che il ciclo (Agent) deve sapere di uno strumento (nome, descrizione, schema dei parametri, esecuzione);
// - Tool<TArgs>: la base degli strumenti. Legge gli argomenti dal JSON del modello e li VALIDA prima di eseguire qualsiasi cosa
//   (i parametri che il modello propone sono dati non fidati);
// - ToolSchema: genera lo schema JSON da mostrare al modello a partire dal record degli argomenti (una sola definizione).
// Il chat_id NON è mai un argomento: lo mette il codice (ToolContext), preso dalla chat da cui arriva il messaggio.

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Eren.Server.Tools;

/// <summary>
/// Come si riconosce che il modello DICE di aver usato lo strumento (le "conferme false"). Ha senso solo per gli strumenti che FANNO qualcosa:
/// uno che legge soltanto non ha niente da confermare. Parole senza accenti e in minuscolo, come i segnali.
/// - Objects: di cosa si parla ("promemoria"); serve insieme a un verbo.
/// - Verbs: le forme del verbo che dichiarano l'azione: passato ("creato", "ho messo"), presente ("creo"), futuro ("creero"), cambio di stato ("impostato").
/// - Promises: frasi che da sole promettono l'azione ("ti avviso"), senza bisogno di un oggetto.
/// - GiveUp: cosa scrivere all'utente se il modello mente anche al secondo tentativo (al posto della frase di cortesia generica): dice cosa non è riuscito
///   e cosa fare ("riprova scrivendo il giorno e l'ora"). Se manca, va la frase di cortesia della chat.
/// </summary>
public sealed record ToolClaims(string[] Objects, string[] Verbs, string[] Promises, string? GiveUp = null)
{
    public static readonly ToolClaims None = new([], [], []);
}

/// <summary>Da dove nasce la richiesta: la chat e il messaggio. Lo decide il codice, non il modello.</summary>
public sealed record ToolContext(Chat Chat, string MessageId);

/// <summary>Il risultato di uno strumento: un testo per il modello. Un errore è solo un testo che comincia con "Errore:": il modello lo spiega all'utente.</summary>
public sealed record ToolResult(string Text, bool IsError = false)
{
    public static ToolResult Ok(string text) => new(text);

    public static ToolResult Error(string detail) => new("Errore: " + detail, IsError: true);
}

/// <summary>Che effetto ha uno strumento: leggere non cambia niente, scrivere crea qualcosa, distruggere toglie qualcosa (si offre solo con un segnale forte).</summary>
public enum ToolEffect { Read, Write, Destroy }

/// <summary>
/// Le parole che fanno pensare che serva uno strumento. Forti = lo chiedono chiaramente; deboli = potrebbero c'entrare.
/// Si scrivono senza accenti e in minuscolo; "riassum" vale per riassumi, riassumere... (le parole si confrontano dall'inizio).
/// </summary>
public sealed record ToolSignals(string[] Strong, string[] Weak, ToolEffect Effect);

/// <summary>Uno strumento scelto per questa domanda: forte = le sue regole complete nel prompt, debole = una sola riga.</summary>
public sealed record SelectedTool(ITool Tool, bool Strong);

/// <summary>Ciò che il ciclo (Agent) deve sapere di uno strumento.</summary>
public interface ITool
{
    string Name { get; }
    string Description { get; }

    /// <summary>I segnali con cui il codice decide, per ogni messaggio, se offrire questo strumento al modello.</summary>
    ToolSignals Signals { get; }


    /// <summary>Le frasi con cui il modello dichiarerebbe di aver usato lo strumento (per scoprire le conferme false).</summary>
    ToolClaims Claims { get; }

    /// <summary>Lo schema JSON dei parametri: quello che vede il modello.</summary>
    string ParametersSchema { get; }

    /// <summary>Esegue lo strumento con gli argomenti scritti dal modello (JSON NON FIDATO). Non lancia per argomenti sbagliati: restituisce un errore come testo.</summary>
    Task<ToolResult> ExecuteAsync(ToolContext context, string argumentsJson, CancellationToken cancellation);
}


/// <summary>La base di uno strumento con argomenti di tipo TArgs: legge il JSON, controlla gli argomenti e solo se sono validi chiama RunAsync.</summary>
public abstract class Tool<TArgs> : ITool where TArgs : class
{
    public virtual ToolClaims Claims => ToolClaims.None; // gli strumenti che fanno qualcosa lo ridefiniscono
  
    private const int MaxErrorLength = 200;
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ToolSignals Signals { get; }

    public string ParametersSchema => _schema ??= ToolSchema.For<TArgs>();
    private string? _schema;

    /// <summary>La logica dello strumento: gli argomenti qui sono già letti e validi, il contesto lo ha deciso il codice.</summary>
    protected abstract Task<ToolResult> RunAsync(ToolContext context, TArgs args, CancellationToken cancellation);

    public async Task<ToolResult> ExecuteAsync(ToolContext context, string argumentsJson, CancellationToken cancellation)
    {
        // 1. lettura: campi mancanti, in più o del tipo sbagliato fanno lanciare JsonException (il messaggio ha il percorso del campo, mai il valore)
        TArgs? args;
        try
        {
            args = JsonSerializer.Deserialize<TArgs>(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, ToolSchema.Json);
        }
        catch (JsonException error)
        {
            return ToolResult.Error("argomenti non validi (" + Shorten(error.Message) + ")");
        }
        if (args is null)
            return ToolResult.Error("argomenti mancanti");

        // 2. regole sui valori ([Range], [StringLength], IValidatableObject)
        var problems = new List<ValidationResult>();
        if (!Validator.TryValidateObject(args, new ValidationContext(args), problems, validateAllProperties: true))
            return ToolResult.Error("argomenti non validi: " + Shorten(string.Join("; ", problems.Select(p => p.ErrorMessage))));

        // 3. solo ora lo strumento esegue
        return await RunAsync(context, args, cancellation);
    }

    private static string Shorten(string text) => text.Length <= MaxErrorLength ? text : text[..MaxErrorLength] + "...";
}

/// <summary>
/// Sceglie quali strumenti offrire al modello per un messaggio: una funzione PURA (testo e strumenti -> strumenti), senza modello e senza database.
/// Meno strumenti = meno token (ognuno costa almeno 270) e meno occasioni di sbagliare. Il codice decide, il modello non lo sa.
/// </summary>
public static class ToolSelector
{
    private const int MaxShortReplyWords = 8;          // oltre, una risposta ha già i suoi segnali
    private const int QuestionFreshSeconds = 15 * 60;  // una domanda di più di 15 minuti fa non vale più
    private static readonly string[] Refusals = ["no", "non", "niente", "nulla", "mai", "neanche", "nemmeno"]; // "no" non è una conferma

    /// <param name="botQuestion">se il messaggio è una risposta breve a una domanda del bot (vedi QuestionBeingAnswered), la domanda: i suoi segnali valgono anche per il messaggio</param>
    public static IReadOnlyList<SelectedTool> Select(string message, IEnumerable<ITool> tools, string? botQuestion = null)
    {
        var text = Normalize(botQuestion is null ? message : message + " " + botQuestion);
        var selected = new List<SelectedTool>();
        foreach (var tool in tools)
        {
            if (tool.Signals.Strong.Any(signal => Contains(text, signal)))
                selected.Add(new SelectedTool(tool, Strong: true));
            else if (tool.Signals.Effect != ToolEffect.Destroy && tool.Signals.Weak.Any(signal => Contains(text, signal)))
                selected.Add(new SelectedTool(tool, Strong: false)); // uno strumento che toglie qualcosa non si offre mai per un segnale debole
        }
        return selected;
    }

    /// <summary>
    /// Le conferme brevi ("sì", "quello della cena") sono STATO DELLA CONVERSAZIONE: da sole non dicono niente, ma rispondono a una domanda del bot.
    /// Restituisce quella domanda se l'ultimo messaggio è una risposta breve (non un rifiuto) a una domanda del bot arrivata subito prima, di poco fa;
    /// altrimenti null. Lo stato si ricava dai messaggi recenti: non c'è niente da salvare. Se tra la domanda e la risposta c'è un altro messaggio
    /// (nei gruppi), non è più una risposta a lei.
    /// </summary>
    public static string? QuestionBeingAnswered(IReadOnlyList<RecentMessage> recent)
    {
        if (recent.Count < 2)
            return null;
        var reply = recent[^1];
        var question = recent[^2];

        if (reply.FromBot || !question.FromBot || !question.Text.Contains('?'))
            return null; // la domanda dev'essere del bot, subito prima della risposta di un utente
        if (reply.Timestamp - question.Timestamp > QuestionFreshSeconds)
            return null;

        var words = Normalize(reply.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > MaxShortReplyWords || Refusals.Contains(words[0]))
            return null;
        return question.Text;
    }

    /// <summary>Minuscolo, senza accenti, solo lettere e cifre separate da uno spazio: "L'ultima ORA, è" diventa "l ultima ora e".</summary>
    public static string Normalize(string text)
    {
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD); // "è" diventa "e" + accento
        var letters = new StringBuilder();
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue; // l'accento
            letters.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return string.Join(' ', letters.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Il segnale compare nel testo, all'inizio di una parola ("ieri" c'è in "ieri sera" ma non in "pieri").</summary>
    internal static bool Contains(string normalizedText, string signal)
    {
        var wanted = Normalize(signal);
        var index = normalizedText.IndexOf(wanted, StringComparison.Ordinal);
        while (index >= 0)
        {
            if (index == 0 || normalizedText[index - 1] == ' ')
                return true;
            index = normalizedText.IndexOf(wanted, index + 1, StringComparison.Ordinal);
        }
        return false;
    }
}

/// <summary>Genera lo schema JSON di un record di argomenti e fissa le regole con cui si leggono (le stesse per lo schema e per la lettura).</summary>
public static class ToolSchema
{
    /// <summary>Nomi in snake_case, campi sconosciuti vietati, campi richiesti obbligatori: il modello deve rispettare esattamente lo schema.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };
public static string For<TArgs>()
    {
        var options = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true, // la radice deve essere solo "object": LM Studio rifiuta ["object","null"]
            TransformSchemaNode = (context, node) =>
            {
                // [Description], [Range] e [StringLength] del record finiscono nello schema: il modello li legge
                if (node is JsonObject schema && context.PropertyInfo?.AttributeProvider?.GetCustomAttributes(inherit: true) is { } attributes)
                {
                    foreach (var attribute in attributes)
                    {
                        switch (attribute)
                        {
                            case DescriptionAttribute description:
                                schema["description"] = description.Description;
                                break;
                            case RangeAttribute range:
                                schema["minimum"] = JsonValue.Create(Convert.ToDouble(range.Minimum));
                                schema["maximum"] = JsonValue.Create(Convert.ToDouble(range.Maximum));
                                break;
                            case StringLengthAttribute length:
                                schema["maxLength"] = length.MaximumLength;
                                break;
                        }
                    }
                }
                return node;
            },
        };
        return JsonSchemaExporter.GetJsonSchemaAsNode(Json, typeof(TArgs), options).ToJsonString();
    }
}