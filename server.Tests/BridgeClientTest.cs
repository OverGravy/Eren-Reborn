// Test di BridgeClient (POST /send verso il bridge) con un bridge FINTO: nessuna rete, nessun WhatsApp.

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eren.Server.Tests;

public class BridgeClientTests
{
    private const string Chat = "120363000000000001@g.us";

    /// <summary>Un bridge finto: ogni richiesta passa dalla funzione data, che restituisce la risposta (o lancia un errore).</summary>
    private sealed class FakeBridge(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellation);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return await answer(request, body, cancellation);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static BridgeClient CreateClient(FakeBridge bridge, ILogger<BridgeClient>? logger = null, TimeSpan? timeout = null) =>
        new(new HttpClient(bridge) { BaseAddress = new Uri("http://127.0.0.1:3001"), Timeout = timeout ?? TimeSpan.FromSeconds(5) },
            logger ?? NullLogger<BridgeClient>.Instance);

    private static FakeBridge Ok(string json = """{"ok":true,"message_id":"3EB0ABC","quoted":false}""") =>
        new((_, _, _) => Task.FromResult(Json(HttpStatusCode.OK, json)));

    [Fact]
    public async Task Manda_POST_send_con_i_nomi_in_snake_case_e_senza_citazione()
    {
        var bridge = Ok();

        await CreateClient(bridge).SendAsync(Chat, "ciao a tutti", cancellation: TestContext.Current.CancellationToken);

        var request = Assert.Single(bridge.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/send", request.Path);
        Assert.Equal("""{"chat_id":"120363000000000001@g.us","text":"ciao a tutti"}""", request.Body); // niente reply_to_message_id
    }

    [Fact]
    public async Task Con_una_citazione_manda_reply_to_message_id()
    {
        var bridge = Ok("""{"ok":true,"message_id":"3EB0ABC","quoted":true}""");

        var sent = await CreateClient(bridge).SendAsync(Chat, "risposta", "ID-DA-CITARE", TestContext.Current.CancellationToken);

        Assert.Equal("""{"chat_id":"120363000000000001@g.us","text":"risposta","reply_to_message_id":"ID-DA-CITARE"}""", bridge.Requests[0].Body);
        Assert.True(sent.Quoted);
    }

    [Fact]
    public async Task Restituisce_l_id_vero_del_messaggio_inviato()
    {
        var sent = await CreateClient(Ok()).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken);

        Assert.Equal(new SentMessage("3EB0ABC", false), sent);
    }

    [Theory]
    [InlineData("""{"ok":true}""")]
    [InlineData("""{"ok":true,"message_id":null}""")]
    [InlineData("""{"ok":true,"message_id":""}""")]
    [InlineData("null")]
    public async Task Se_il_bridge_non_da_l_id_il_messaggio_risulta_inviato_senza_id(string json)
    {
        var sent = await CreateClient(Ok(json)).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken);

        Assert.Null(sent.MessageId);
        Assert.False(sent.Quoted);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)] // WhatsApp non connesso
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Un_errore_del_bridge_diventa_BridgeException_con_il_codice(HttpStatusCode status)
    {
        var bridge = new FakeBridge((_, _, _) => Task.FromResult(Json(status, """{"ok":false,"error":"qualcosa"}""")));

        var error = await Assert.ThrowsAsync<BridgeException>(() => CreateClient(bridge).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken));

        Assert.Equal((int)status, error.StatusCode);
    }

    [Fact]
    public async Task Bridge_spento_diventa_BridgeException_senza_codice()
    {
        var bridge = new FakeBridge((_, _, _) => throw new HttpRequestException("connessione rifiutata"));

        var error = await Assert.ThrowsAsync<BridgeException>(() => CreateClient(bridge).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken));

        Assert.Null(error.StatusCode);
    }

    [Fact]
    public async Task Bridge_troppo_lento_diventa_BridgeException()
    {
        var bridge = new FakeBridge(async (_, _, cancellation) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellation); // non risponde mai in tempo
            return Json(HttpStatusCode.OK, "{}");
        });

        await Assert.ThrowsAsync<BridgeException>(() =>
            CreateClient(bridge, timeout: TimeSpan.FromMilliseconds(100)).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Se_chi_chiama_annulla_non_e_un_errore_del_bridge()
    {
        var bridge = new FakeBridge(async (_, _, cancellation) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellation);
            return Json(HttpStatusCode.OK, "{}");
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient(bridge).SendAsync(Chat, "ciao", cancellation: cancel.Token));
    }

    [Fact]
    public async Task Una_risposta_che_non_e_JSON_diventa_BridgeException()
    {
        var bridge = new FakeBridge((_, _, _) => Task.FromResult(Json(HttpStatusCode.OK, "<html>non sono json</html>")));

        await Assert.ThrowsAsync<BridgeException>(() => CreateClient(bridge).SendAsync(Chat, "ciao", cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Il_testo_del_messaggio_non_finisce_mai_nel_log()
    {
        var logger = new ListLogger();
        var secret = "TESTO-SEGRETO-DA-NON-LOGGARE";

        await CreateClient(Ok(), logger).SendAsync(Chat, secret, cancellation: TestContext.Current.CancellationToken);
        var failing = new FakeBridge((_, _, _) => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}")));
        await Assert.ThrowsAsync<BridgeException>(() => CreateClient(failing, logger).SendAsync(Chat, secret, cancellation: TestContext.Current.CancellationToken));

        Assert.NotEmpty(logger.Lines);
        Assert.DoesNotContain(logger.Lines, line => line.Contains(secret));
        Assert.Contains(logger.Lines, line => line.Contains(Chat)); // chat e id sì
    }

    [Theory]
    [InlineData("http://127.0.0.1:3001", true)]
    [InlineData("http://localhost:3001", true)]
    [InlineData("http://example.com:3001", false)]
    [InlineData("http://192.168.1.20:3001", false)]
    public void Il_bridge_si_accetta_solo_su_un_indirizzo_locale(string url, bool valid)
    {
        var settings = new BridgeSettings { Url = url };

        var ok = Validator.TryValidateObject(settings, new ValidationContext(settings), [], validateAllProperties: true);

        Assert.Equal(valid, ok);
    }

    // ---- prova ESPLICITA con il bridge VERO: manda un messaggio vero su WhatsApp ----
    //   EREN_TEST_CHAT=159815951237150@lid dotnet test -- --explicit only --filter-class "*BridgeClientTests"
    [Fact(Explicit = true)]
    public async Task Il_bridge_vero_invia_un_messaggio_e_restituisce_l_id()
    {
        var chat = Environment.GetEnvironmentVariable("EREN_TEST_CHAT") ?? throw new InvalidOperationException("Imposta EREN_TEST_CHAT con il chat_id di prova");
        var client = new BridgeClient(new HttpClient { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);

        var first = await client.SendAsync(chat, "Prova BridgeClient: messaggio 1", cancellation: TestContext.Current.CancellationToken);
        var second = await client.SendAsync(chat, "Prova BridgeClient: messaggio 2, cita il primo", first.MessageId, TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(first.MessageId));
        Assert.True(second.Quoted);
    }

    private sealed class ListLogger : ILogger<BridgeClient>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}