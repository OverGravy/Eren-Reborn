// Test di POST /incoming: comandi, chat registrate o no, doppioni, salvataggio, chat_id non valido e quali messaggi finiscono in coda.
// Ogni test avvia un server vero in memoria con un database TEMPORANEO (mai quello vero) e due chat registrate.
// Il lavoratore delle risposte qui NON gira: i test guardano cosa entra in coda. Cosa succede dopo è in ReplyWorkerTests.

using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Eren.Server.Tests;

// xUnit crea una NUOVA istanza della classe per ogni test: InitializeAsync prepara server e database, DisposeAsync li butta.
public class IncomingTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";          // registrato
    private const string Private = "391111111111@s.whatsapp.net";    // registrato
    private const string Unknown = "120363999999999999@g.us";        // NON registrato

    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"eren-test-{Guid.NewGuid():N}.db");
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private Channel<ReplyJob> _queue = null!; // la coda dei lavori di risposta (la stessa del server)

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // il lavoratore delle risposte non deve girare: i lavori restano in coda e il test li legge (ConfigureTestServices passa per ultimo)
            builder.ConfigureTestServices(services =>
                services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ReplyWorker))));

            // ConfigureAppConfiguration passa per ultimo: vince anche sul file appsettings.Local.json di chi sviluppa
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _databaseFile,
                ["LmStudio:Model"] = "modello-finto", // il vero Model sta in appsettings.Local.json; qui serve solo che la configurazione sia valida
                ["LmStudio:ManageLmStudio"] = "false", // i test non devono MAI lanciare il vero lms (scaricherebbe i modelli veri)
                ["Bot:SeedChats:0"] = Group,
                ["Bot:SeedChats:1"] = Private,
                ["Bot:QueueLimit"] = "2", // coda piccola, per provare facilmente il caso "coda piena"
            }));
        });
        _client = _factory.CreateClient(); // avvia il server: migrazioni e chat iniziali
        _queue = _factory.Services.GetRequiredService<Channel<ReplyJob>>();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // rilascia il file (serve su Windows)
        foreach (var file in new[] { _databaseFile, _databaseFile + "-wal", _databaseFile + "-shm" })
            File.Delete(file);
    }

    /// <summary>Manda un messaggio come farebbe il bridge e restituisce il testo di "reply" (null = il bot tace).</summary>
    private async Task<string?> PostAsync(string chatId, string messageId, string text, string senderName = "Anna", string senderId = "u1@lid")
    {
        var response = await _client.PostAsJsonAsync("/incoming", new
        {
            chat_id = chatId,
            message_id = messageId,
            sender_id = senderId,
            sender_name = senderName,
            text,
            file_path = (string?)null,
            reply_to_message_id = (string?)null,
            timestamp = 1780000000,
        }, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.GetProperty("reply").GetString();
    }

    /// <summary>I lavori che ci sono ora in coda (li toglie).</summary>
    private List<ReplyJob> TakeJobs()
    {
        var jobs = new List<ReplyJob>();
        while (_queue.Reader.TryRead(out var job))
            jobs.Add(job);
        return jobs;
    }

    /// <summary>Apre il database di prova e fa girare una lettura.</summary>
    private async Task<T> ReadDbAsync<T>(Func<ErenDb, Task<T>> read)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<ErenDb>>().CreateDbContextAsync();
        return await read(db);
    }

    [Fact]
    public async Task Le_chat_iniziali_nascono_con_i_valori_giusti()
    {
        var chats = await ReadDbAsync(db => db.Chats.OrderBy(c => c.ChatId).ToListAsync());

        Assert.Equal(2, chats.Count);
        var group = chats.Single(c => c.ChatId == Group);
        var priv = chats.Single(c => c.ChatId == Private);
        Assert.Equal(("group", "name"), (group.Kind, group.ReplyMode));     // gruppi: risponde solo se chiamato
        Assert.Equal(("private", "always"), (priv.Kind, priv.ReplyMode));   // privati: sempre
        Assert.Equal("Eren", group.BotName);
        Assert.False(string.IsNullOrWhiteSpace(group.SystemPrompt));        // il prompt iniziale è stato copiato
        Assert.False(string.IsNullOrWhiteSpace(group.ErrorReply));
    }

    [Fact]
    public async Task Ping_nel_gruppo_risponde_e_non_salva_nulla()
    {
        Assert.Equal("pong 🏓", await PostAsync(Group, "m1", "!ping"));
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Id_nel_gruppo_risponde_con_l_id_della_chat()
    {
        Assert.Equal(Group, await PostAsync(Group, "m1", "!id"));
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Ping_e_Id_rispondono_anche_in_privato_e_nelle_chat_non_registrate()
    {
        Assert.Equal("pong 🏓", await PostAsync(Private, "m1", "!ping"));
        Assert.Equal(Unknown, await PostAsync(Unknown, "m2", "!id"));
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Chat_non_registrata_e_ignorata_senza_salvare_nulla()
    {
        Assert.Null(await PostAsync(Unknown, "m1", "ciao"));

        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
        Assert.Equal(0, await ReadDbAsync(db => db.Senders.CountAsync()));
        Assert.Equal(2, await ReadDbAsync(db => db.Chats.CountAsync())); // nessuna chat creata da un messaggio
    }

    [Fact]
    public async Task Messaggio_normale_si_salva_e_non_riceve_risposta()
    {
        Assert.Null(await PostAsync(Group, "m1", "ciao a tutti"));

        var saved = await ReadDbAsync(db => db.Messages.SingleAsync());
        Assert.Equal(("m1", Group, "ciao a tutti", false), (saved.MessageId, saved.ChatId, saved.Body, saved.FromBot));
        Assert.Equal("u1@lid", saved.SenderId);
    }

    [Fact]
    public async Task Lo_stesso_messaggio_consegnato_due_volte_si_salva_una_volta()
    {
        await PostAsync(Group, "m1", "ciao");
        Assert.Null(await PostAsync(Group, "m1", "ciao"));

        Assert.Equal(1, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Lo_stesso_id_in_chat_diverse_non_e_un_doppione()
    {
        await PostAsync(Group, "m1", "ciao");
        await PostAsync(Private, "m1", "ciao");

        Assert.Equal(2, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Help_risponde_e_la_risposta_si_salva_come_del_bot()
    {
        var reply = await PostAsync(Group, "m1", "!HELP"); // maiuscole ignorate

        Assert.NotNull(reply);
        Assert.Contains("!ping", reply); // nei gruppi l'elenco comprende i comandi di servizio
        var botMessage = await ReadDbAsync(db => db.Messages.SingleAsync(m => m.FromBot));
        Assert.Equal(reply, botMessage.Body);
        Assert.Null(botMessage.SenderId);
        Assert.StartsWith("bot-", botMessage.MessageId);
    }

    [Fact]
    public async Task Help_in_privato_elenca_i_comandi()
    {
        var reply = await PostAsync(Private, "m1", "!help");

        Assert.NotNull(reply);
        Assert.Contains("!ping", reply);
        Assert.Contains("!help", reply);
    }

    [Fact]
    public async Task Il_nome_del_mittente_si_aggiorna_se_cambia()
    {
        await PostAsync(Group, "m1", "uno", senderName: "Anna");
        await PostAsync(Group, "m2", "due", senderName: "Anna B");

        var sender = await ReadDbAsync(db => db.Senders.SingleAsync());
        Assert.Equal("Anna B", sender.Name);
    }

    [Fact]
    public async Task In_privato_il_messaggio_si_salva_va_in_coda_e_la_risposta_di_incoming_e_vuota()
    {
        Assert.Null(await PostAsync(Private, "m1", "come stai?")); // risposta immediata: il bridge non aspetta il modello

        Assert.Equal([new ReplyJob(Private, "m1")], TakeJobs());
        Assert.Equal(1, await ReadDbAsync(db => db.Messages.CountAsync(m => !m.FromBot)));
    }

    [Fact]
    public async Task Nel_gruppo_senza_nome_nessun_lavoro_in_coda_ma_il_messaggio_si_salva()
    {
        Assert.Null(await PostAsync(Group, "m1", "che bella giornata"));

        Assert.Empty(TakeJobs());
        Assert.Equal(1, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Theory]
    [InlineData("Eren, che ore sono?")]
    [InlineData("ciao eren")]
    [InlineData("EREN!")]
    [InlineData("@Eren aiuto")]
    public async Task Nel_gruppo_chiamato_per_nome_il_lavoro_va_in_coda(string text)
    {
        Assert.Null(await PostAsync(Group, "m1", text));

        Assert.Equal([new ReplyJob(Group, "m1")], TakeJobs());
    }

    [Theory]
    [InlineData("Erenne è un bel nome")]
    [InlineData("Karen ha scritto ieri")]
    [InlineData("che serenità")]
    public async Task Nel_gruppo_il_nome_deve_essere_una_parola_intera(string text)
    {
        Assert.Null(await PostAsync(Group, "m1", text));

        Assert.Empty(TakeJobs());
    }

    [Fact]
    public async Task Un_messaggio_doppio_non_va_in_coda_due_volte()
    {
        await PostAsync(Private, "m1", "ciao");
        Assert.Null(await PostAsync(Private, "m1", "ciao"));

        Assert.Single(TakeJobs());
    }

    [Fact]
    public async Task I_comandi_e_le_chat_non_registrate_non_vanno_in_coda()
    {
        await PostAsync(Private, "m1", "!help");
        await PostAsync(Private, "m2", "!ping");
        await PostAsync(Unknown, "m3", "ciao");

        Assert.Empty(TakeJobs());
    }

    [Fact]
    public async Task Con_la_coda_piena_va_in_chat_la_frase_di_cortesia_e_il_messaggio_resta_salvato()
    {
        var errorReply = await ReadDbAsync(db => db.Chats.Where(c => c.ChatId == Private).Select(c => c.ErrorReply).SingleAsync());

        Assert.Null(await PostAsync(Private, "m1", "uno"));   // la coda del test ha posto per 2 lavori
        Assert.Null(await PostAsync(Private, "m2", "due"));
        Assert.Equal(errorReply, await PostAsync(Private, "m3", "tre")); // piena: risposta immediata con la frase di cortesia

        Assert.Equal([new ReplyJob(Private, "m1"), new ReplyJob(Private, "m2")], TakeJobs()); // il terzo non è entrato
        Assert.Equal(3, await ReadDbAsync(db => db.Messages.CountAsync())); // ma è salvato come tutti gli altri
    }

    [Fact]
    public async Task Fatto_posto_in_coda_i_messaggi_tornano_ad_essere_accettati()
    {
        await PostAsync(Private, "m1", "uno");
        await PostAsync(Private, "m2", "due");
        TakeJobs(); // il lavoratore ne ha presi due

        Assert.Null(await PostAsync(Private, "m3", "tre"));
        Assert.Single(TakeJobs());
    }

    [Fact]
    public void Il_server_sa_creare_il_client_del_bridge_con_indirizzo_e_tempo_delle_impostazioni()
    {
        var client = _factory.Services.GetRequiredService<BridgeClient>(); // se la registrazione in Program.cs è sbagliata, fallisce qui

        Assert.NotNull(client);
    }

    [Fact]
    public async Task Chat_id_non_valido_e_scartato()
    {
        Assert.Null(await PostAsync("non-valido", "m1", "!help"));
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
    }
}
