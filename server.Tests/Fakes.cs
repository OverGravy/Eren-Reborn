// I finti dei test del percorso di un messaggio: il modello (FakeLlm), il bridge (FakeBridgeHandler) e un logger che si può leggere.

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Eren.Server.Tests;

/// <summary>Il modello finto: registra le chiamate e risponde con il testo deciso dal test; può fallire o restare bloccato finché il test lo sblocca.</summary>
public sealed class FakeLlm : ILlm
{
    private readonly object _lock = new();
    private readonly List<IReadOnlyList<LlmMessage>> _calls = [];
    private int _running;

    /// <summary>Le chiamate ricevute finora (una copia: si può leggere mentre il lavoratore va avanti).</summary>
    public IReadOnlyList<IReadOnlyList<LlmMessage>> Calls { get { lock (_lock) return _calls.ToList(); } }
    public Func<IReadOnlyList<LlmMessage>, string> Answer { get; set; } = _ => "risposta finta";
    public Exception? Error { get; set; }                 // se impostato, il modello "fallisce" con questa eccezione
    public TaskCompletionSource? Gate { get; set; }       // se impostato, ogni chiamata aspetta che il test lo completi
    public int MaxConcurrent { get; private set; }        // quante chiamate sono state in corso insieme (deve restare 1)

    public async Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default)
    {
        lock (_lock)
        {
            _calls.Add(messages);
            MaxConcurrent = Math.Max(MaxConcurrent, ++_running);
        }
        try
        {
            if (Gate is not null)
                await Gate.Task.WaitAsync(cancellation);
            if (Error is not null)
                throw Error;
            return new LlmReply(Answer(messages), 5, TimeSpan.FromMilliseconds(1));
        }
        finally
        {
            lock (_lock) _running--;
        }
    }
}

/// <summary>Il bridge finto: registra ogni POST /send e risponde come farebbe il bridge vero (id progressivi), oppure con l'errore deciso dal test.</summary>
public sealed class FakeBridgeHandler : HttpMessageHandler
{
    public sealed record SentRequest(string ChatId, string Text, string? ReplyToMessageId);

    private readonly object _lock = new();
    private readonly List<SentRequest> _requests = [];
    private int _counter;

    public IReadOnlyList<SentRequest> Requests { get { lock (_lock) return _requests.ToList(); } }
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;   // per esempio 503 = WhatsApp non connesso
    public bool OmitId { get; set; }                                  // il bridge risponde senza message_id

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
        var root = json.RootElement;
        int number;
        string? replyTo;
        lock (_lock)
        {
            number = ++_counter;
            replyTo = root.TryGetProperty("reply_to_message_id", out var reply) ? reply.GetString() : null;
            _requests.Add(new SentRequest(root.GetProperty("chat_id").GetString()!, root.GetProperty("text").GetString()!, replyTo));
        }

        // come il bridge vero: se gli si chiede di citare un messaggio (che ha in cache) risponde quoted: true
        var body = Status == HttpStatusCode.OK
            ? $$"""{"ok":true,"message_id":{{(OmitId ? "null" : $"\"3EB0FAKE{number}\"")}},"quoted":{{(replyTo is null ? "false" : "true")}}}"""
            : """{"ok":false,"error":"errore finto del bridge"}""";
        return new HttpResponseMessage(Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

/// <summary>Un logger che tiene le righe scritte, per controllare cosa finisce nel log.</summary>
public sealed class ListLogger<T> : ILogger<T>
{
    private readonly List<string> _lines = [];
    public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToList(); } }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception.GetType().Name));
    }
}

/// <summary>Aspetta che una condizione diventi vera (i lavori in coda girano su un altro thread): niente pause a caso, un limite di tempo chiaro.</summary>
public static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int seconds = 5)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Tempo scaduto: {what}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 5)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Tempo scaduto: {what}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
