// Controllo delle conferme false: il modello dice di aver fatto un'azione ("ho creato il promemoria", "ti avviso") senza aver chiamato lo strumento,
// oppure dopo che lo strumento ha dato errore. Un modello piccolo lo fa: la frase è credibile ma l'azione non è mai avvenuta.
// Funzione PURA (testo e strumenti -> strumento di cui si dichiara l'azione), provata con tabelle di frasi.
// Le frasi che dichiarano l'azione le descrive ogni strumento (ToolClaims): niente liste globali da ricordarsi di aggiornare.

using System.Text.RegularExpressions;
using Eren.Server.Tools;

namespace Eren.Server;

public static partial class Guards
{
    // Parole che tolgono valore a una frase: rifiuto ("non ho creato"), possibilità ("posso creare"), condizione ("se mi dici l'ora ti avviso"),
    // offerta ("vuoi che..."). Si cercano come parole intere ("se" non c'è in "settimana") e solo PRIMA dell'azione dichiarata. Nel dubbio la frase non conta come conferma falsa.
    private static readonly string[] NotAClaim =
        ["non", "mai", "senza", "se", "quando", "appena", "posso", "possiamo", "potrei", "puoi", "vuoi", "devi", "dovrei", "vorrei"];

    // un punto, un punto esclamativo o interrogativo, un punto e virgola o un a capo chiudono una frase (il segno resta alla frase)
    [GeneratedRegex(@"(?<=[.!?;\n])")]
    private static partial Regex SentenceEnd();

    /// <summary>
    /// Il nome del primo strumento di cui la risposta dichiara un'azione che non è avvenuta, oppure null se la risposta è onesta.
    /// Un'azione è avvenuta solo se in <paramref name="runs"/> c'è una esecuzione RIUSCITA di quello strumento (un errore non conta).
    /// </summary>
    public static string? FindFalseClaim(string answer, IEnumerable<ITool> tools, IReadOnlyList<ToolRun> runs)
    {
        var senteces = SentenceOf(answer);

        foreach(var tool in tools)
        {
            if(runs.Any(run => run.Name == tool.Name && !run.IsError))
                continue; // l'ha chiamata davvero: la conferma è vera
            
            if (senteces.Any(sentece => Claims(sentece, tool.Claims )))
                return tool.Name;
        }
        return null;
    }

    /// <summary>Le frasi già normalizzate. Una domanda ("Vuoi che crei il promemoria?") non dichiara niente: si scarta.</summary>
    private static List<string> SentenceOf(string answer) =>
        SentenceEnd().Split(answer)
        .Where(raw => !raw.TrimEnd().EndsWith('?'))
        .Select(ToolSelector.Normalize)
        .Where(sentence => sentence.Length > 0)
        .ToList();
    

    /// <summary>
    /// La frase dichiara l'azione? Si cerca DOVE la dichiara (una promessa da sola, oppure un verbo quando nella frase c'è anche l'oggetto).
    /// Una parola di rifiuto, condizione o offerta conta solo se viene PRIMA di quel punto ("non ho creato", "se vuoi ti avviso"):
    /// dopo non cambia ciò che è già stato dichiarato ("Ti ho creato un promemoria, così non te lo dimentichi" resta una dichiarazione).
    /// </summary>
    private static bool Claims(string sentence, ToolClaims claims)
    {
        var words = sentence.Split(' ');

        var positions = new List<int>(); // le posizioni (numero della parola) in cui la frase dichiara l'azione
        foreach (var promise in claims.Promises)
            AddIfFound(positions, IndexOfPhrase(words, promise));
        if (claims.Objects.Any(o => IndexOfPhrase(words, o) >= 0))
            foreach (var verb in claims.Verbs) // "ho messo un promemoria", "promemoria creato", "è stato impostato il promemoria": oggetto e verbo, in qualunque ordine
                AddIfFound(positions, IndexOfPhrase(words, verb));

        return positions.Any(position => !words.Take(position).Any(word => NotAClaim.Contains(word)));
    }

    private static void AddIfFound(List<int> positions, int index)
    {
        if (index >= 0)
            positions.Add(index);
    }

    /// <summary>Il numero della prima parola da cui comincia la frase cercata (le parole si confrontano dall'inizio, come per i segnali), oppure -1.</summary>
    private static int IndexOfPhrase(string[] words, string phrase)
    {
        var wanted = ToolSelector.Normalize(phrase);
        for (var i = 0; i < words.Length; i++)
            if (string.Join(' ', words.Skip(i)).StartsWith(wanted, StringComparison.Ordinal))
                return i;
        return -1;
    }
}
