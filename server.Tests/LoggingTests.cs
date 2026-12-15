// Test del formato dei log: la riga vuota dopo l'ultima riga di ogni messaggio, e solo lì.

using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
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

    // ---------- dove vanno i log ----------

    private static string ReadSharing(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // il server lo tiene aperto in scrittura
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void I_test_scrivono_i_log_in_una_cartella_temporanea_e_non_in_quella_vera()
    {
        var directory = Environment.GetEnvironmentVariable("Log__Directory");

        Assert.Equal(TestSetup.LogDirectory, directory);
        Assert.StartsWith(Path.GetTempPath(), directory);
        Assert.DoesNotContain(Path.Combine(ProjectPaths.Root, "logs"), directory);
    }

    [Fact]
    public async Task Il_server_scrive_il_log_nella_cartella_di_Log_Directory_e_un_messaggio_doppio_non_e_un_errore()
    {
        var logs = Path.Combine(Path.GetTempPath(), $"eren-log-test-{Guid.NewGuid():N}");
        var databaseFile = Path.Combine(Path.GetTempPath(), $"eren-log-test-{Guid.NewGuid():N}.db");
        try
        {
            // ConfigureAppConfiguration passa per ultimo: vince anche sul file appsettings.Local.json di chi sviluppa (UseSetting no)
            var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Log:Directory"] = logs,
                    ["Database:Path"] = databaseFile,
                    ["LmStudio:Model"] = "modello-finto",
                    ["LmStudio:ManageLmStudio"] = "false", // i test non devono MAI lanciare il vero lms
                    ["Bot:SeedChats:0"] = "120363000000000001@g.us",
                })));
            await using (factory)
            using (var client = factory.CreateClient())
            {
                // lo stesso messaggio due volte, come se il bridge lo consegnasse due volte: il secondo INSERT viene rifiutato dal database (previsto)
                for (var i = 0; i < 2; i++)
                    (await client.PostAsJsonAsync("/incoming", new
                    {
                        chat_id = "120363000000000001@g.us", message_id = "m1", sender_id = "u1@lid", sender_name = "Anna", text = "ciao a tutti",
                        file_path = (string?)null, reply_to_message_id = (string?)null, timestamp = 1780000000,
                    }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
            }

            var file = Assert.Single(Directory.GetFiles(logs, "server_*.log"));      // il file è nella cartella data da Log:Directory
            var text = ReadSharing(file);
            Assert.Contains("Avvio del server", text);
            Assert.Contains("Messaggio doppio ignorato", text);                       // il doppione lo gestisce il codice...
            Assert.DoesNotContain("Failed executing DbCommand", text);               // ...e non sembra un guasto
            Assert.DoesNotContain(" ERR ", text);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databaseFile, databaseFile + "-wal", databaseFile + "-shm" })
                File.Delete(path);
            if (Directory.Exists(logs))
                Directory.Delete(logs, recursive: true);
        }
    }
}
