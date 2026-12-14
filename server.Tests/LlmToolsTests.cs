// Test degli strumenti in Llm (fase 4a): il modello riceve l'elenco degli strumenti, può CHIEDERE di usarne uno, e il risultato gli si rimanda.
// Si usa un finto LM Studio (un piccolo server su 127.0.0.1) che registra le richieste e risponde con JSON preparati: così si vede
// ESATTAMENTE cosa Llm manda e come legge la risposta, senza modello vero.

using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

/// <summary>Un finto LM Studio: risponde a POST /v1/chat/completions con le risposte preparate dal test e conserva le richieste ricevute.</summary>
public sealed class FakeLmStudioServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Queue<string> _responses = new();
    private readonly List<JsonDocument> _requests = [];
    private readonly object _lock = new();

    private FakeLmStudioServer(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }
    public IReadOnlyList<JsonDocument> Requests { get { lock (_lock) return _requests.ToList(); } }

    public static async Task<FakeLmStudioServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0"); // porta libera scelta dal sistema
        builder.Logging.ClearProviders();
        var app = builder.Build();

        FakeLmStudioServer? server = null;
        app.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            var document = await JsonDocument.ParseAsync(request.Body);
            string response;
            lock (server!._lock)
            {
                server._requests.Add(document);
                response = server._responses.Count > 0 ? server._responses.Dequeue() : Answer("risposta finta");
            }
            return Results.Content(response, "application/json");
        });
        await app.StartAsync();
        server = new FakeLmStudioServer(app, app.Urls.First() + "/v1");
        return server;
    }

    public void Enqueue(string completionJson)
    {
        lock (_lock) _responses.Enqueue(completionJson);
    }

    /// <summary>Una risposta di LM Studio con solo testo.</summary>
    public static string Answer(string text) => Completion($"{JsonSerializer.Serialize(text)}", "", "stop");

    /// <summary>Una risposta di LM Studio che CHIEDE di usare strumenti (e, facoltativo, scrive anche del testo).</summary>
    public static string ToolCalls(string? text, params (string Id, string Name, string ArgumentsJson)[] calls) =>
        Completion(text is null ? "null" : JsonSerializer.Serialize(text),
            ",\"tool_calls\":[" + string.Join(",", calls.Select(c =>
                $"{{\"id\":\"{c.Id}\",\"type\":\"function\",\"function\":{{\"name\":\"{c.Name}\",\"arguments\":{JsonSerializer.Serialize(c.ArgumentsJson)}}}}}")) + "]",
            "tool_calls");

    private static string Completion(string contentJson, string extraMessageFields, string finishReason) =>
        "{\"id\":\"chatcmpl-test\",\"object\":\"chat.completion\",\"created\":1,\"model\":\"modello-finto\",\"choices\":[{\"index\":0,"
        + $"\"message\":{{\"role\":\"assistant\",\"content\":{contentJson}{extraMessageFields}}},\"finish_reason\":\"{finishReason}\"}}],"
        + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}";

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

public class LlmToolsTests : IAsyncLifetime
{
    // lo schema JSON dei parametri di uno strumento d'esempio (in 4b si genera dal record dello strumento)
    private const string AddSchema = """{"type":"object","properties":{"a":{"type":"number"},"b":{"type":"number"}},"required":["a","b"]}""";
    private static readonly LlmTool AddNumbers = new("add_numbers", "Somma due numeri", AddSchema);

    private FakeLmStudioServer _server = null!;
    private Llm _llm = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await FakeLmStudioServer.StartAsync();
        var options = Options.Create(new LmStudioSettings { Model = "modello-finto", BaseUrl = _server.BaseUrl, ManageLmStudio = false });
        _llm = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private static readonly LlmMessage[] Question = [new LlmMessage(LlmRole.User, "quanto fa 17 + 25?")];

    private JsonElement LastRequest() => _server.Requests.Last().RootElement;

    [Fact]
    public async Task Gli_strumenti_offerti_arrivano_al_modello_con_nome_descrizione_e_schema()
    {
        await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        var tool = Assert.Single(LastRequest().GetProperty("tools").EnumerateArray());
        Assert.Equal("function", tool.GetProperty("type").GetString());
        var function = tool.GetProperty("function");
        Assert.Equal("add_numbers", function.GetProperty("name").GetString());
        Assert.Equal("Somma due numeri", function.GetProperty("description").GetString());
        Assert.Equal(["a", "b"], function.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Senza_strumenti_la_richiesta_non_ha_il_campo_tools()
    {
        await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken);

        Assert.False(LastRequest().TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task Non_si_manda_mai_tool_choice()
    {
        await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        // "required" toglierebbe al modello la possibilità di rifiutare un ordine nascosto in un messaggio (prompt injection)
        Assert.False(LastRequest().TryGetProperty("tool_choice", out _));
    }

    [Fact]
    public async Task Il_thinking_si_spegne_solo_con_reasoning_effort_none()
    {
        await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken);
        await _llm.CompleteAsync(Question, thinking: true, TestContext.Current.CancellationToken);

        Assert.Equal("none", _server.Requests[0].RootElement.GetProperty("reasoning_effort").GetString());
        Assert.False(_server.Requests[1].RootElement.TryGetProperty("reasoning_effort", out _)); // acceso = nessun parametro
    }

    [Fact]
    public async Task La_richiesta_di_uno_strumento_si_legge_senza_testo()
    {
        _server.Enqueue(FakeLmStudioServer.ToolCalls(null, ("call_1", "add_numbers", """{"a":17,"b":25}""")));

        var reply = await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        Assert.Equal("", reply.Text); // niente testo: non è un errore, il modello ha chiesto uno strumento
        var call = Assert.Single(reply.ToolCalls);
        Assert.Equal(new LlmToolCall("call_1", "add_numbers", """{"a":17,"b":25}"""), call);
    }

    [Fact]
    public async Task Il_modello_puo_chiedere_piu_strumenti_e_scrivere_anche_del_testo()
    {
        _server.Enqueue(FakeLmStudioServer.ToolCalls("Un attimo", ("c1", "add_numbers", """{"a":1,"b":2}"""), ("c2", "add_numbers", """{"a":3,"b":4}""")));

        var reply = await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        Assert.Equal("Un attimo", reply.Text);
        Assert.Equal(["c1", "c2"], reply.ToolCalls.Select(c => c.Id));
    }

    [Fact]
    public async Task Se_il_modello_risponde_a_parole_non_ci_sono_chiamate()
    {
        _server.Enqueue(FakeLmStudioServer.Answer("Ciao!"));

        var reply = await _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        Assert.Equal("Ciao!", reply.Text);
        Assert.Empty(reply.ToolCalls);
    }

    [Fact]
    public async Task Una_risposta_senza_testo_e_senza_strumenti_resta_un_errore()
    {
        _server.Enqueue(FakeLmStudioServer.Answer(""));

        await Assert.ThrowsAsync<LlmException>(() =>
            _llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]));
    }

    [Fact]
    public async Task Se_il_server_di_LM_Studio_e_spento_si_prova_a_prepararlo()
    {
        // porta 1 su 127.0.0.1: connessione rifiutata, come LM Studio spento. Il comando lms NON esiste: così il test non lancia mai il vero lms
        // e l'errore "Comando lms non trovato" dimostra che il tentativo di preparare LM Studio è partito
        var options = Options.Create(new LmStudioSettings { Model = "x", BaseUrl = "http://127.0.0.1:1/v1", ManageLmStudio = true, LmsCommand = "comando-che-non-esiste-eren" });
        var llm = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);

        var error = await Assert.ThrowsAsync<LlmException>(() => llm.CompleteAsync(Question, thinking: false, TestContext.Current.CancellationToken));

        Assert.Contains("Comando lms non trovato", error.Message);
    }

    [Fact]
    public async Task Le_chiamate_e_i_risultati_si_rimandano_al_modello_nel_formato_giusto()
    {
        var call = new LlmToolCall("call_1", "add_numbers", """{"a":17,"b":25}""");
        LlmMessage[] conversation =
        [
            new LlmMessage(LlmRole.User, "quanto fa 17 + 25?"),
            new LlmMessage(LlmRole.Assistant, "") { ToolCalls = [call] },   // il modello aveva chiesto lo strumento...
            LlmMessage.ToolResult("call_1", "42"),                          // ...e questo è il risultato
        ];

        await _llm.CompleteAsync(conversation, thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        var messages = LastRequest().GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["user", "assistant", "tool"], messages.Select(m => m.GetProperty("role").GetString()));
        var requested = Assert.Single(messages[1].GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("call_1", requested.GetProperty("id").GetString());
        Assert.Equal("add_numbers", requested.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("""{"a":17,"b":25}""", requested.GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("call_1", messages[2].GetProperty("tool_call_id").GetString()); // il risultato dice a quale chiamata risponde
        Assert.Contains("42", messages[2].GetProperty("content").ToString());
    }

    [Fact]
    public async Task I_nomi_degli_strumenti_vanno_nel_log_ma_non_gli_argomenti()
    {
        var lines = new List<string>();
        var options = Options.Create(new LmStudioSettings { Model = "modello-finto", BaseUrl = _server.BaseUrl, ManageLmStudio = false });
        var llm = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), new CapturingLogger<Llm>(lines));
        _server.Enqueue(FakeLmStudioServer.ToolCalls(null, ("call_1", "add_numbers", """{"a":"ARGOMENTO-SEGRETO","b":2}""")));

        await llm.CompleteAsync([new LlmMessage(LlmRole.User, "TESTO-SEGRETO-DELL-UTENTE")], thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        Assert.Contains(lines, line => line.Contains("add_numbers"));
        Assert.DoesNotContain(lines, line => line.Contains("SEGRETO"));
    }

    // ---- prova ESPLICITA con LM Studio VERO: il giro completo domanda -> richiesta di strumento -> risultato -> risposta ----
    //   dotnet test -- --explicit only --filter-class "*LlmToolsTests"
    [Fact(Explicit = true)]
    public async Task Il_modello_vero_chiede_lo_strumento_e_poi_usa_il_risultato()
    {
        var model = Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";
        var options = Options.Create(new LmStudioSettings { Model = model });
        var real = new Llm(options, new LmStudio(options, NullLogger<LmStudio>.Instance), NullLogger<Llm>.Instance);
        var system = new LlmMessage(LlmRole.System, "Sei un assistente. Per fare le somme usa SEMPRE lo strumento add_numbers, non calcolare a mente.");
        var user = new LlmMessage(LlmRole.User, "Quanto fa 17 più 25?");

        var first = await real.CompleteAsync([system, user], thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        var call = Assert.Single(first.ToolCalls);
        Assert.Equal("add_numbers", call.Name);
        using var arguments = JsonDocument.Parse(call.ArgumentsJson);
        Assert.Equal(42, arguments.RootElement.GetProperty("a").GetDouble() + arguments.RootElement.GetProperty("b").GetDouble());

        var second = await real.CompleteAsync(
            [system, user, new LlmMessage(LlmRole.Assistant, first.Text) { ToolCalls = [call] }, LlmMessage.ToolResult(call.Id, "42")],
            thinking: false, TestContext.Current.CancellationToken, tools: [AddNumbers]);

        Assert.Contains("42", second.Text);
        Assert.Empty(second.ToolCalls);
    }

    private sealed class CapturingLogger<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }
}
