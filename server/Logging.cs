// Il formato dei log (console e file) e la riga vuota che separa i log di un messaggio da quelli del successivo.
// Un messaggio lascia più righe (salvato, accodato, strumenti offerti, risposta inviata...): la riga vuota dopo l'ultima le raggruppa.

using Serilog.Core;
using Serilog.Events;

namespace Eren.Server;

/// <summary>I formati delle righe di log. {Separator} è la riga vuota (o niente) che aggiunge GroupSeparatorEnricher.</summary>
public static class LogFormats
{
    public const string Console = "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}{Separator:l}";
    public const string File = "{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3} {SourceContext} {Message:lj}{NewLine}{Exception}{Separator:l}";
}

/// <summary>Aggiunge a ogni riga la proprietà Separator: una riga vuota dopo le righe che CHIUDONO il percorso di un messaggio, niente per le altre.</summary>
public sealed class GroupSeparatorEnricher : ILogEventEnricher
{
    // l'inizio del testo delle righe che chiudono un messaggio: il lavoro di risposta finito, oppure un messaggio che non produce nessun lavoro
    private static readonly string[] EndOfGroup =
    [
        "Lavoro concluso",
        "!ping", "!id",
        "Messaggio ignorato", "Messaggio doppio ignorato", "Messaggio scartato",
        "Coda piena",
    ];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var closes = EndOfGroup.Any(start => logEvent.MessageTemplate.Text.StartsWith(start, StringComparison.Ordinal));
        // la proprietà c'è SEMPRE (vuota o con la riga vuota): se mancasse, Serilog scriverebbe "{Separator}" nel log
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Separator", closes ? Environment.NewLine : ""));
    }
}

/// <summary>Una riga di log per la console della dashboard.</summary>
public sealed record LogLine(long Number, DateTimeOffset Time, LogEventLevel Level, string Source, string Message, bool EndsGroup);

/// <summary>
/// Le ultime righe di log del backend, in memoria (al massimo 1000), per la console della dashboard. È un sink di Serilog: riceve le stesse righe
/// del file e della console, quindi mai il testo dei messaggi. Chi guarda si iscrive a Added per le righe nuove.
/// </summary>
public sealed class LogBuffer : ILogEventSink
{
    public const int Capacity = 1000;

    private readonly object _lock = new();
    private readonly LinkedList<LogLine> _lines = new();
    private long _counter;

    /// <summary>Scatta a ogni riga nuova (da un thread qualsiasi: chi si iscrive deve passare al proprio).</summary>
    public event Action<LogLine>? Added;

    public void Emit(LogEvent logEvent)
    {
        var source = logEvent.Properties.TryGetValue("SourceContext", out var context) ? context.ToString().Trim('"') : "";
        var message = logEvent.RenderMessage();
        if (logEvent.Exception is not null)
            message += $" [{logEvent.Exception.GetType().Name}: {logEvent.Exception.Message}]";
        var endsGroup = logEvent.Properties.TryGetValue("Separator", out var separator) && separator.ToString().Trim('"').Length > 0; // la riga che chiude un messaggio

        LogLine line;
        lock (_lock)
        {
            line = new LogLine(++_counter, logEvent.Timestamp, logEvent.Level, source[(source.LastIndexOf('.') + 1)..], message, endsGroup);
            _lines.AddLast(line);
            while (_lines.Count > Capacity)
                _lines.RemoveFirst();
        }
        Added?.Invoke(line);
    }

    /// <summary>Le righe che ci sono adesso, dalla più vecchia.</summary>
    public IReadOnlyList<LogLine> Snapshot()
    {
        lock (_lock)
            return _lines.ToList();
    }

    public void Clear()
    {
        lock (_lock)
            _lines.Clear();
    }
}

/// <summary>
/// Legge il file di log del bridge (un altro processo, quindi si legge il suo file in logs/bridge/): le ultime righe e, a ogni chiamata successiva,
/// quelle scritte da allora. Se il bridge si riavvia nasce un file nuovo e si passa a quello.
/// Il bridge decide da solo dove scrivere (dal suo .env, che il backend non legge): si guarda il file più recente di tutte le cartelle indicate.
/// </summary>
public sealed class BridgeLogTail(IReadOnlyList<string> directories)
{
    private string? _file;
    private long _position;

    /// <summary>Prima chiamata: le ultime <paramref name="initialLines"/> righe. Poi: solo le righe nuove (lista vuota se non ce ne sono).</summary>
    public IReadOnlyList<string> ReadNew(int initialLines = 200)
    {
        var newest = directories.Where(Directory.Exists)
            .SelectMany(directory => Directory.GetFiles(directory, "bridge_*.log"))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (newest is null)
            return [];

        using var stream = new FileStream(newest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // il bridge lo tiene aperto in scrittura
        var first = newest != _file;
        _file = newest;
        if (first)
        {
            var all = ReadAllLines(stream);
            _position = stream.Length;
            return all.Count > initialLines ? all.GetRange(all.Count - initialLines, initialLines) : all;
        }

        if (stream.Length < _position) // il file è stato riscritto da capo
            _position = 0;
        stream.Seek(_position, SeekOrigin.Begin);
        var lines = ReadAllLines(stream);
        _position = stream.Length;
        return lines;
    }

    private static List<string> ReadAllLines(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true); // lo stream serve ancora a chi chiama (per sapere dove siamo arrivati)
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }
}
