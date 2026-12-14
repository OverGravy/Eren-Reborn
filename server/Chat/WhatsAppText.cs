// Pulizia del testo del modello per WhatsApp: **x** -> *x*, liste con "-", niente titoli, tabelle, blocchi di codice, link in markdown.
// Le regole di chat_rules.txt lo chiedono già, ma un modello piccolo non sempre obbedisce: qui lo garantisce il codice.

using System.Text.RegularExpressions;

namespace Eren.Server;

public static class WhatsAppText
{
    // regex per capire i pezzi di testo 
    private static readonly Regex Fence = new(@"^\s*```");                                          // ``` oppure ```csharp
    private static readonly Regex HorizontalRule = new(@"^\s*([-*_])(\s*\1){2,}\s*$");              // ---  ***  ___
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$");                // # Titolo
    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$"); // |---|---|
    private static readonly Regex TableRow = new(@"^\s*\|(.+)\|\s*$");                              // | a | b |
    private static readonly Regex Bullet = new(@"^\s*[*+•-]\s+");                                   // * voce  + voce  • voce  - voce
    private static readonly Regex Bold = new(@"\*{2,3}(?=\S)(.+?)(?<=\S)\*{2,3}|__(?=\S)(.+?)(?<=\S)__");
    private static readonly Regex Strike = new(@"~~(?=\S)(.+?)(?<=\S)~~");
    private static readonly Regex Link = new(@"\[([^\]\n]+)\]\((https?://[^)\s]+)\)");
    private static readonly Regex InlineCode = new(@"`([^`\n]+)`");

    /// <summary>Trasforma il markdown del modello nel formato di WhatsApp. Il testo dentro i blocchi di codice non si tocca (si tolgono solo le recinzioni).</summary>
    public static string Clean(string text)
    {
        var result = new List<string>();
        var inCode = false;

        foreach (var original in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Fence.IsMatch(original))
            {
                inCode = !inCode; // la riga con ``` sparisce, il codice resta come testo semplice
                continue;
            }

            // la riga "|---|---|" di una tabella sparisce del tutto (una linea "---" invece diventa una riga vuota: separa i paragrafi)
            if (!inCode && !HorizontalRule.IsMatch(original) && TableSeparator.IsMatch(original))
                continue;


            result.Add(inCode ? original.TrimEnd() : CleanLine(original).TrimEnd());
        }

        var joined = string.Join("\n", result);
        return Regex.Replace(joined, @"\n{3,}", "\n\n").Trim();
    }


    private static string CleanLine(string line)
    {
        if (HorizontalRule.IsMatch(line))
            return "";

        // tabella: "| a | b |" -> "a - b"
        var row = TableRow.Match(line);
        if (row.Success)
            line = string.Join(" - ", row.Groups[1].Value.Split('|').Select(cell => cell.Trim()).Where(cell => cell.Length > 0));

        line = Bullet.Replace(line, "- ");                       // PRIMA del grassetto: "* voce" è una lista, "*voce*" è un grassetto
        line = InlineCode.Replace(line, "$1");
        line = Bold.Replace(line, match => $"*{(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value)}*");
        line = Strike.Replace(line, "~$1~");
        line = Link.Replace(line, match =>
            match.Groups[1].Value == match.Groups[2].Value ? match.Groups[2].Value : $"{match.Groups[1].Value} ({match.Groups[2].Value})");

        // titolo: diventa una riga in grassetto (se è già in grassetto non si raddoppia)
        var heading = Heading.Match(line);
        if (heading.Success)
        {
            var title = heading.Groups[1].Value;
            line = title.StartsWith('*') && title.EndsWith('*') ? title : $"*{title}*";
        }
        return line;
    }
}
