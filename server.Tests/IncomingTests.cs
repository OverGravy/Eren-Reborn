// Test del percorso di un messaggio (POST /incoming): comandi, chat registrate o no, doppioni, salvataggio, chat_id non valido.
// Ogni test avvia un server vero in memoria con un database TEMPORANEO (mai quello vero) e due chat registrate.

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;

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

    private readonly FakeLlm _llm = new(); // il modello finto: i test non chiamano mai LM Studio

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // al posto dell'Llm vero si usa quello finto (ConfigureTestServices passa per ultimo: vince sulla registrazione di Program.cs)
            builder.ConfigureTestServices(services => services.AddSingleton<ILlm>(_llm));

            // ConfigureAppConfiguration passa per ultimo: vince anche sul file appsettings.Local.json di chi sviluppa
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _databaseFile,
                ["LmStudio:Model"] = "modello-finto", // il vero Model sta in appsettings.Local.json; qui serve solo che la configurazione sia valida
                ["LmStudio:ManageLmStudio"] = "false", // i test non devono MAI lanciare il vero lms (scaricherebbe i modelli veri)
                ["Bot:SeedChats:0"] = Group,
                ["Bot:SeedChats:1"] = Private,
            }));
        });
        _client = _factory.CreateClient(); // avvia il server: migrazioni e chat iniziali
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

        // 2 messaggi dell'utente (il privato riceve anche una risposta del bot, che non conta)
        Assert.Equal(2, await ReadDbAsync(db => db.Messages.CountAsync(m => !m.FromBot)));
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
    public async Task In_privato_il_modello_risponde_sempre_e_il_testo_e_pulito_per_WhatsApp()
    {
        _llm.Answer = _ => "**Ciao** Anna!";

        var reply = await PostAsync(Private, "m1", "come stai?");

        Assert.Equal("*Ciao* Anna!", reply); // **x** -> *x*
        var botMessage = await ReadDbAsync(db => db.Messages.SingleAsync(m => m.FromBot));
        Assert.Equal("*Ciao* Anna!", botMessage.Body); // si salva il testo pulito, come è andato in chat
        Assert.Single(_llm.Calls);
    }

    [Fact]
    public async Task Nel_gruppo_senza_nome_il_modello_non_viene_chiamato_ma_il_messaggio_si_salva()
    {
        Assert.Null(await PostAsync(Group, "m1", "che bella giornata"));

        Assert.Empty(_llm.Calls);
        Assert.Equal(1, await ReadDbAsync(db => db.Messages.CountAsync()));
    }

    [Theory]
    [InlineData("Eren, che ore sono?")]
    [InlineData("ciao eren")]
    [InlineData("EREN!")]
    [InlineData("@Eren aiuto")]
    public async Task Nel_gruppo_chiamato_per_nome_risponde(string text)
    {
        Assert.Equal("risposta finta", await PostAsync(Group, "m1", text));
        Assert.Single(_llm.Calls);
    }

    [Theory]
    [InlineData("Erenne è un bel nome")]
    [InlineData("Karen ha scritto ieri")]
    [InlineData("che serenità")]
    public async Task Nel_gruppo_il_nome_deve_essere_una_parola_intera(string text)
    {
        Assert.Null(await PostAsync(Group, "m1", text));
        Assert.Empty(_llm.Calls);
    }

    [Fact]
    public async Task Il_modello_riceve_i_messaggi_della_chat_e_mai_quelli_di_un_altra()
    {
        await PostAsync(Private, "p1", "segreto-privato-123"); // un'altra chat registrata
        await PostAsync(Group, "g1", "pranzo da Luigi", senderName: "Marco", senderId: "u2@lid");
        await PostAsync(Group, "g2", "Eren, dove pranziamo?", senderName: "Anna");

        var messages = _llm.Calls.Last();
        var system = messages.Single(m => m.Role == LlmRole.System).Text;
        var user = messages.Single(m => m.Role == LlmRole.User).Text;

        Assert.Contains("Ti chiami Eren.", system);
        Assert.Contains("Data e ora attuali (Europe/Rome)", system);
        Assert.Contains("Marco: pranzo da Luigi", user);
        Assert.Contains("Anna: Eren, dove pranziamo?", user);
        Assert.DoesNotContain("segreto-privato-123", user);   // una chat non vede mai i dati di un'altra
        Assert.DoesNotContain("segreto-privato-123", system);
        Assert.DoesNotContain("pranzo da Luigi", system);     // i messaggi non entrano mai nelle istruzioni
    }

    [Fact]
    public async Task Le_risposte_precedenti_del_bot_entrano_nel_contesto_con_il_nome_del_bot()
    {
        await PostAsync(Private, "m1", "uno");
        await PostAsync(Private, "m2", "due");

        var user = _llm.Calls.Last().Single(m => m.Role == LlmRole.User).Text;

        Assert.Contains("Anna: uno", user);
        Assert.Contains("Eren: risposta finta", user);
        Assert.Contains("Anna: due", user);
        Assert.True(user.IndexOf("Anna: uno", StringComparison.Ordinal) < user.IndexOf("Anna: due", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Se_il_modello_non_risponde_va_in_chat_solo_la_frase_di_cortesia()
    {
        _llm.Fail = true;
        var errorReply = await ReadDbAsync(db => db.Chats.Where(c => c.ChatId == Private).Select(c => c.ErrorReply).SingleAsync());

        var reply = await PostAsync(Private, "m1", "ciao");

        Assert.Equal(errorReply, reply);
        Assert.DoesNotContain("finto", reply); // il testo tecnico dell'errore non arriva mai in chat
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync(m => m.FromBot))); // la frase di cortesia non è una risposta: non si salva
        Assert.Equal(1, await ReadDbAsync(db => db.Messages.CountAsync(m => !m.FromBot))); // il messaggio dell'utente sì
    }

    [Fact]
    public async Task Se_la_risposta_e_vuota_dopo_la_pulizia_va_in_chat_la_frase_di_cortesia()
    {
        _llm.Answer = _ => "---"; // una linea orizzontale: dopo la pulizia non resta nulla
        var errorReply = await ReadDbAsync(db => db.Chats.Where(c => c.ChatId == Private).Select(c => c.ErrorReply).SingleAsync());

        Assert.Equal(errorReply, await PostAsync(Private, "m1", "ciao"));
    }

    [Fact]
    public async Task Un_messaggio_doppio_non_richiama_il_modello()
    {
        await PostAsync(Private, "m1", "ciao");
        Assert.Null(await PostAsync(Private, "m1", "ciao"));

        Assert.Single(_llm.Calls);
    }

    [Fact]
    public async Task I_comandi_non_chiamano_il_modello()
    {
        await PostAsync(Private, "m1", "!help");
        await PostAsync(Private, "m2", "!ping");

        Assert.Empty(_llm.Calls);
    }

    [Fact]
    public async Task Chat_id_non_valido_e_scartato()
    {
        Assert.Null(await PostAsync("non-valido", "m1", "!help"));
        Assert.Equal(0, await ReadDbAsync(db => db.Messages.CountAsync()));
    }
}

/// <summary>Il modello finto dei test: registra le chiamate e risponde con il testo deciso dal test (o fallisce).</summary>
public sealed class FakeLlm : ILlm
{
    public List<IReadOnlyList<LlmMessage>> Calls { get; } = [];
    public Func<IReadOnlyList<LlmMessage>, string> Answer { get; set; } = _ => "risposta finta";
    public bool Fail { get; set; }

    public Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default)
    {
        Calls.Add(messages);
        if (Fail)
            throw new LlmException("errore finto del modello");
        return Task.FromResult(new LlmReply(Answer(messages), 5, TimeSpan.FromMilliseconds(1)));
    }
}
