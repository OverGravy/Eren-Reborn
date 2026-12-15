// I finti dei test del percorso di un messaggio: il modello (FakeLlm), il bridge (FakeBridgeHandler) e un logger che si può leggere.

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json;
using Eren.Server.Tools;
using Microsoft.Extensions.Logging;

namespace Eren.Server.Tests;

/// <summary>Il modello finto: registra le chiamate e risponde con il testo deciso dal test; può fallire o restare bloccato finché il test lo sblocca.</summary>
public sealed class FakeLlm : ILlm
{
    private readonly object _lock = new();
    private readonly List<IReadOnlyList<LlmMessage>> _calls = [];
    private readonly Queue<LlmReply> _script = new();
    private readonly List<IReadOnlyList<LlmTool>> _toolsOffered = [];
    private readonly List<bool> _thinking = [];
    private int _running;

    /// <summary>Le chiamate ricevute finora (una copia: si può leggere mentre il lavoratore va avanti).</summary>
    public IReadOnlyList<IReadOnlyList<LlmMessage>> Calls { get { lock (_lock) return _calls.ToList(); } }
    /// <summary>Gli strumenti offerti al modello a ogni chiamata (vuoto se nessuno).</summary>
    public IReadOnlyList<IReadOnlyList<LlmTool>> ToolsOffered { get { lock (_lock) return _toolsOffered.ToList(); } }
    /// <summary>Se a ogni chiamata il thinking era acceso (il secondo tentativo dopo una conferma falsa lo accende).</summary>
    public IReadOnlyList<bool> ThinkingUsed { get { lock (_lock) return _thinking.ToList(); } }
    public Func<IReadOnlyList<LlmMessage>, string> Answer { get; set; } = _ => "risposta finta";
    public Exception? Error { get; set; }                 // se impostato, il modello "fallisce" con questa eccezione
    public TaskCompletionSource? Gate { get; set; }       // se impostato, ogni chiamata aspetta che il test lo completi
    public int MaxConcurrent { get; private set; }        // quante chiamate sono state in corso insieme (deve restare 1)

    /// <summary>Prepara le prossime risposte (testo e/o richieste di strumenti): finché ce ne sono, ogni chiamata prende la prossima.</summary>
    public void Enqueue(params LlmReply[] replies)
    {
        lock (_lock)
            foreach (var reply in replies)
                _script.Enqueue(reply);
    }

    /// <summary>Una risposta del modello che CHIEDE strumenti.</summary>
    public static LlmReply AsksFor(params (string Id, string Name, string ArgumentsJson)[] calls) =>
        new("", 1, TimeSpan.Zero) { ToolCalls = calls.Select(c => new LlmToolCall(c.Id, c.Name, c.ArgumentsJson)).ToList() };

    /// <summary>Una risposta del modello a parole.</summary>
    public static LlmReply Says(string text) => new(text, 1, TimeSpan.Zero);

    public async Task<LlmReply> CompleteAsync(IReadOnlyList<LlmMessage> messages, bool thinking, CancellationToken cancellation = default, IReadOnlyList<LlmTool>? tools = null)
    {
        lock (_lock)
        {
            _calls.Add(messages.ToList()); // una COPIA: l'Agent aggiunge messaggi alla stessa lista dopo ogni giro
            _toolsOffered.Add(tools?.ToList() ?? []);
            _thinking.Add(thinking);
            MaxConcurrent = Math.Max(MaxConcurrent, ++_running);
        }
        try
        {
            if (Gate is not null)
                await Gate.Task.WaitAsync(cancellation);
            if (Error is not null)
                throw Error;
            lock (_lock)
            {
                if (_script.Count > 0)
                    return _script.Dequeue();
            }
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

/// <summary>Gli argomenti dello strumento di prova: due numeri e una nota facoltativa.</summary>
public sealed record AddArgs
{
    [Description("Primo numero")]
    [Range(-1000, 1000)]
    public required double A { get; init; }

    [Description("Secondo numero")]
    [Range(-1000, 1000)]
    public required double B { get; init; }

    [StringLength(20)]
    public string? Note { get; init; }
}

/// <summary>Uno strumento di prova che somma due numeri: ricorda con che contesto e quante volte è stato eseguito.</summary>
public sealed class AddTool(string? giveUp = null) : Tool<AddArgs>
{
    public override string Name => "add_numbers";
    public override string Description => "Somma due numeri";
    public override ToolSignals Signals { get; } = new(Strong: ["somma", "quanto fa"], Weak: ["numeri"], Effect: ToolEffect.Read);
    // come dichiarerebbe di averlo usato: "ho sommato i numeri", "somma calcolata", "ti avviso"
    public override ToolClaims Claims { get; } = new(Objects: ["somma", "numeri", "risultato"], Verbs: ["sommato", "sommo", "calcolato", "calcolo"], Promises: ["ti avviso"], GiveUp: giveUp);

    public int Runs { get; private set; }
    public ToolContext? LastContext { get; private set; }

    protected override Task<ToolResult> RunAsync(ToolContext context, AddArgs args, CancellationToken cancellation)
    {
        Runs++;
        LastContext = context;
        return Task.FromResult(ToolResult.Ok((args.A + args.B).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
}

/// <summary>Uno strumento che si rompe sempre (per provare che non abbatte la risposta).</summary>
public sealed class BrokenTool : ITool
{
    public string Name => "broken";
    public string Description => "Si rompe";
    public ToolSignals Signals { get; } = new(Strong: ["rotto"], Weak: [], Effect: ToolEffect.Read);
    public ToolClaims Claims => ToolClaims.None;
    public string ParametersSchema => """{"type":"object","properties":{}}""";

    public Task<ToolResult> ExecuteAsync(ToolContext context, string argumentsJson, CancellationToken cancellation) =>
        throw new InvalidOperationException("bug finto nello strumento: DETTAGLIO-SEGRETO");
}

/// <summary>Un tool_rules.txt per i test: quello vero più le sezioni degli strumenti finti (add_numbers e broken), così il prompt si costruisce anche con loro.</summary>
public static class TestToolRules
{
    public static readonly string File = Create();

    private static string Create()
    {
        var real = System.IO.File.ReadAllText(Path.Combine(ProjectPaths.Root, "server", "prompts", "tool_rules.txt"));
        var path = Path.Combine(Path.GetTempPath(), $"eren-tool-rules-test-{Guid.NewGuid():N}.txt");
        System.IO.File.WriteAllText(path, real + """

            ## add_numbers piene
            Somme: per sommare due numeri usa add_numbers.

            ## add_numbers breve
            Somme: add_numbers serve solo se chiedono di sommare.

            ## broken piene
            Rotto: usa broken.

            ## broken breve
            Rotto: broken.
            """);
        return path;
    }
}

/// <summary>
/// Un orologio finto (TimeProvider): il tempo passa solo quando lo decide il test con Advance. Task.Delay(…, orologio) crea un timer su di lui:
/// quando il tempo avanza abbastanza, il timer scatta. Così "tra 30 minuti" si prova in un istante.
/// </summary>
public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }

    /// <summary>Quanti timer stanno aspettando (il servizio è "in attesa": il test può far passare il tempo).</summary>
    public int PendingTimers { get { lock (_lock) return _timers.Count(t => t.DueAt is not null); } }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_lock) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Fa passare il tempo e fa scattare i timer scaduti.</summary>
    public void Advance(TimeSpan by)
    {
        List<FakeTimer> due;
        lock (_lock)
        {
            _now += by;
            due = _timers.Where(t => t.DueAt is not null && t.DueAt <= _now).ToList();
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private void Remove(FakeTimer timer) { lock (_lock) _timers.Remove(timer); }

    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime; // i timer di Task.Delay non si ripetono: il period si ignora
            return true;
        }

        public void Fire()
        {
            lock (clock._lock) DueAt = null;
            callback(state);
        }

        public void Dispose() => clock.Remove(this);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
