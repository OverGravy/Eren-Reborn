// Test del formato dei log: la riga vuota dopo l'ultima riga di ogni messaggio, e solo lì.

using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace Eren.Server.Tests;

public class LoggingTests
{
    private sealed class ListSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    /// <summary>Scrive le righe con il formato vero della console e restituisce il testo uscito.</summary>
    private static string Write(Action<Serilog.ILogger> log)
    {
        var sink = new ListSink();
        using var logger = new LoggerConfiguration().Enrich.With(new GroupSeparatorEnricher()).WriteTo.Sink(sink).CreateLogger();
        log(logger);

        var formatter = new MessageTemplateTextFormatter(LogFormats.Console);
        using var writer = new StringWriter { NewLine = "\n" };
        foreach (var logEvent in sink.Events)
            formatter.Format(logEvent, writer);
        return writer.ToString();
    }

    private static string[] Lines(string text) => text.Split('\n').Select(line => line.Length > 9 ? line[9..] : line).ToArray(); // senza "HH:mm:ss "

    [Fact]
    public void Dopo_l_ultima_riga_di_un_messaggio_c_e_una_riga_vuota()
    {
        var text = Write(log =>
        {
            log.Information("Messaggio salvato: chat={ChatId} id={MessageId}", "a@g.us", "m1");
            log.Information("Risposta accodata: chat={ChatId} id={MessageId}", "a@g.us", "m1");
            log.Information("Lavoro concluso: chat={ChatId} id={MessageId} durata={Millis} ms", "a@g.us", "m1", 1200);
            log.Information("Messaggio salvato: chat={ChatId} id={MessageId}", "a@g.us", "m2");
        });

        var lines = text.Split('\n');
        var concluded = Array.FindIndex(lines, l => l.Contains("Lavoro concluso"));
        Assert.Equal("", lines[concluded + 1]);                           // la riga vuota
        Assert.Contains("Messaggio salvato", lines[concluded + 2]);       // poi il messaggio successivo
        Assert.DoesNotContain(lines.Take(concluded), l => l == "");       // dentro lo stesso messaggio nessuna riga vuota
    }

    [Theory]
    [InlineData("!ping nella chat {ChatId}")]
    [InlineData("!id nella chat {ChatId}")]
    [InlineData("Messaggio ignorato: chat non registrata ({ChatId})")]
    [InlineData("Messaggio doppio ignorato: chat={ChatId}")]
    [InlineData("Messaggio scartato: chat_id, message_id o sender_id non validi")]
    [InlineData("Coda piena: messaggio non accodato (chat {ChatId})")]
    public void Anche_i_messaggi_che_non_producono_un_lavoro_chiudono_il_gruppo(string template)
    {
        var text = Write(log => log.Information(template, "a@g.us"));

        Assert.EndsWith("\n\n", text); // la riga e poi una riga vuota
    }

    [Theory]
    [InlineData("Messaggio salvato: chat={ChatId}")]
    [InlineData("Risposta accodata: chat={ChatId}")]
    [InlineData("Strumenti offerti: chat={ChatId}")]
    [InlineData("Risposta inviata: chat={ChatId}")]
    public void Le_righe_a_meta_di_un_messaggio_non_hanno_la_riga_vuota(string template)
    {
        var text = Write(log => log.Information(template, "a@g.us"));

        Assert.EndsWith("\n", text);
        Assert.DoesNotContain("\n\n", text);
    }

    [Fact]
    public void Il_segnaposto_non_compare_mai_nel_testo()
    {
        var text = Write(log => log.Information("Qualunque riga {Valore}", 3));

        Assert.DoesNotContain("Separator", text);
    }

    [Fact]
    public void Anche_il_formato_del_file_ha_la_riga_vuota()
    {
        var sink = new ListSink();
        using var logger = new LoggerConfiguration().Enrich.With(new GroupSeparatorEnricher()).WriteTo.Sink(sink).CreateLogger();
        logger.Information("Lavoro concluso: chat={ChatId}", "a@g.us");

        using var writer = new StringWriter { NewLine = "\n" };
        new MessageTemplateTextFormatter(LogFormats.File).Format(sink.Events.Single(), writer);

        Assert.EndsWith("\n\n", writer.ToString());
    }
}
