// Avvio del server: configurazione, log, rotte (/incoming, /health) e, più avanti, la dashboard Blazor.
// Ascolta SOLO su 127.0.0.1.
using Eren.Server;
using Eren.Server.Tools;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;
using System.Threading.Channels;

// Log di emergenza: serve se il server non riesce nemmeno ad avviarsi (per esempio una configurazione sbagliata)
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();

// La cartella dei log: Log:Directory (relativa alla radice del progetto), di default logs/server
static string LogDirectory(IConfiguration configuration) => Path.GetFullPath(configuration["Log:Directory"] ?? "logs/server", ProjectPaths.Root);

try
{
    var builder = WebApplication.CreateBuilder(args); // il file di impostazioni locali, se manca nessun problema, se c'è vince lui   

    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true);

    // log : console + un file al giorno in Log:Directory (di default logs/server/; i test lo spostano in una cartella temporanea).
    // Ma il testo dei messaggi solo: chat_id, id, lunghezza, esiti.

    // preserveStaticLogger: serve ai test, che avviano più server nello stesso processo (il log di emergenza si può "congelare" una volta sola)
    builder.Host.UseSerilog(preserveStaticLogger: true, configureLogger: (context, services, logging) => logging
       .MinimumLevel.Information()
       .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning) // le richieste web in dettaglio non servono
       .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning) // niente comandi SQL nel log
       .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Update", LogEventLevel.Fatal) // il doppione è previsto: niente stack trace nel log
       .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Fatal) // lo stesso per l'INSERT rifiutato: lo gestisce IncomingHandler, non deve sembrare un guasto
       .Enrich.FromLogContext()
       .Enrich.With(new GroupSeparatorEnricher()) // riga vuota dopo l'ultima riga di ogni messaggio (vedi Logging.cs)
       .WriteTo.Console(outputTemplate: LogFormats.Console)
       .WriteTo.File(
           Path.Combine(LogDirectory(context.Configuration), "server_.log"), // Serilog aggiunge la data: server_20261206.log
           rollingInterval: RollingInterval.Day,
           outputTemplate: LogFormats.File));

    // Impostazioni: ogni sezione di appsettings.json diventa un record, controllato all'avvio
    builder.Services.AddOptions<BridgeSettings>().BindConfiguration("Bridge").ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddOptions<DatabaseSettings>().BindConfiguration("Database").ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddOptions<BotSettings>().BindConfiguration("Bot").ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddOptions<LmStudioSettings>().BindConfiguration("LmStudio").ValidateDataAnnotations().ValidateOnStart();

    // Il bridge scrive il JSON in snake_case (chat_id, message_id...): C# di default si aspetta camelCase
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

    // Database: una "fabbrica" di ErenDb (ogni operazione ne crea uno nuovo e lo chiude: mai un DbContext lungo condiviso)
    builder.Services.AddDbContextFactory<ErenDb>((services, options) =>
    {
        var database = services.GetRequiredService<IOptions<DatabaseSettings>>().Value;
        Directory.CreateDirectory(Path.GetDirectoryName(database.FullPath)!); // crea data/ se manca
        options.UseSqlite($"Data Source={database.FullPath};Default Timeout=5");
    });

    //fabbrica di app web
    builder.WebHost.UseUrls("http://127.0.0.1:8001"); // 8001 in sviluppo, 8000 al passaggio dal vecchio backend

    // il client per inviare messaggi al bridge: l'indirizzo e il tempo massimo vengono da Bridge:Url e Bridge:TimeoutSeconds
    builder.Services.AddHttpClient<BridgeClient>((services, client) =>
    {
        var bridge = services.GetRequiredService<IOptions<BridgeSettings>>().Value;
        client.BaseAddress = new Uri(bridge.Url);
        client.Timeout = TimeSpan.FromSeconds(bridge.TimeoutSeconds);
    });

    // la coda dei lavori di risposta: /incoming ci mette un lavoro e risponde subito, il lavoratore li esegue uno alla volta (c'è una sola GPU)
    builder.Services.AddSingleton(services => Channel.CreateBounded<ReplyJob>(new BoundedChannelOptions(services.GetRequiredService<IOptions<BotSettings>>().Value.QueueLimit)
    {
        FullMode = BoundedChannelFullMode.Wait, // con TryWrite: coda piena = scrittura rifiutata subito (non si blocca nessuno)
        SingleReader = true,
    }));
    builder.Services.AddSingleton<ITool, CancelReminderTool>(); // annulla: l'id lo prende dall'elenco "Promemoria in attesa" del prompt
    builder.Services.AddSingleton<ITool, CreateReminderTool>(); // promemoria: salva nel database e sveglia il ReminderService
    builder.Services.AddSingleton<ITool, SummarizeTool>(); // gli strumenti: l'Agent li riceve tutti come lista (ogni nuovo strumento si aggiunge qui)
    builder.Services.AddSingleton<Agent>(); // il ciclo degli strumenti (per ora nessuno strumento registrato)
    builder.Services.AddHostedService<ReplyWorker>();
    builder.Services.AddSingleton(TimeProvider.System); // l'orologio: i test ne usano uno finto
    builder.Services.AddSingleton<ReminderService>();   // il servizio dei promemoria è anche un servizio in background: lo avvia l'host
    builder.Services.AddHostedService(services => services.GetRequiredService<ReminderService>());
    builder.Services.AddSingleton<IncomingHandler>();
    builder.Services.AddSingleton<LmStudio>();
    builder.Services.AddSingleton<ILlm, Llm>();
    builder.Services.AddSingleton<Prompts>();

    var app = builder.Build();

    // posiziona le possibili richieste su i vari path 
    app.MapGet("/health", () => new { status = "ok" });
    app.MapPost("/incoming", (IncomingMessage message, IncomingHandler handler) => handler.HandleAsync(message));

    // dove sta il database
    var databasePath = app.Services.GetRequiredService<IOptions<DatabaseSettings>>().Value.FullPath;
    // log diavvio 
    app.Logger.LogInformation("Avvio del server su 127.0.0.1:8001. Database: {Database}. Log: {LogDirectory}", databasePath, LogDirectory(app.Configuration));
    // esegue la migrazione all'avvio 
    var dbFactory = app.Services.GetRequiredService<IDbContextFactory<ErenDb>>();
    await ErenDb.MigrateAsync(dbFactory);
    var seeded = await ErenDb.SeedChatsAsync(dbFactory, app.Services.GetRequiredService<IOptions<BotSettings>>().Value);
    app.Logger.LogInformation("Chat create dalla configurazione (Bot:SeedChats): {Count}", seeded);

    // lo crea ora: se chat_rules.txt manca, il server si ferma all'avvio e non al primo messaggio
    app.Services.GetRequiredService<Prompts>();

    // controllo/preparo LM studio in background
    var lmStudio = app.Services.GetRequiredService<LmStudio>();
    var lmSettings = app.Services.GetRequiredService<IOptions<LmStudioSettings>>().Value;
    if (lmSettings.ManageLmStudio)
        _ = Task.Run(async () =>
        {
            try { await lmStudio.EnsureReadyAsync(); }
            catch (Exception error) // un errore in un Task non aspettato sparirebbe in silenzio: va nel log
            {
                app.Logger.LogWarning("LM Studio non preparato all'avvio: {ErrorType}: {Message}", error.GetType().Name, error.Message);
            }
        });

    // avvio applicazione
    app.Run();
}
catch (Exception error) when (error is not HostAbortedException) // HostAbortedException: lo usano gli strumenti di EF e i test, non è un errore
{
    Log.Fatal(error, "Il server non è partito");
}
finally
{
    Log.CloseAndFlush(); // scrive le ultime righe di log prima di uscire
}

public partial class Program; // serve ai test (WebApplicationFactory)