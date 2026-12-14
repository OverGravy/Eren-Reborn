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
