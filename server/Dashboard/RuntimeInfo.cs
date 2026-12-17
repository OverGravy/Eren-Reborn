// Ciò che il backend sa SOLO mentre gira, e che la dashboard mostra: i contatori «dall'avvio» (si azzerano a ogni riavvio),
// le chat non registrate viste di recente (solo id e nome, in memoria) e il semaforo che ferma il lavoratore mentre si cambia il modello.
// Niente di tutto questo si salva nel database e niente contiene il testo dei messaggi.

namespace Eren.Server;

/// <summary>Come è andato un lavoro di risposta (per i contatori).</summary>
public enum JobOutcome { Answered, Courtesy, ModelError, NotSent, Discarded, Failed }

/// <summary>Una fotografia dei contatori dall'avvio.</summary>
public sealed record RuntimeSnapshot(
    DateTimeOffset StartedAt, int Answers, double AverageMs, long MaxMs, int Courtesy, int ModelErrors, int NotSent,
    int SecondAttempts, int FalseConfirmations, IReadOnlyDictionary<string, ToolCount> Tools);

public sealed record ToolCount(int Runs, int Errors);

/// <summary>I contatori dall'avvio: risposte, tempi, errori del modello, strumenti usati, secondi tentativi.</summary>
public sealed class RuntimeStats
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ToolCount> _tools = [];
    private int _answers, _courtesy, _modelErrors, _notSent, _secondAttempts, _falseConfirmations;
    private long _totalMs, _maxMs;

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Un lavoro di risposta è finito: come, e in quanti millisecondi.</summary>
    public void RecordJob(JobOutcome outcome, long milliseconds)
    {
        lock (_lock)
        {
            switch (outcome)
            {
                case JobOutcome.Answered:
                    _answers++;
                    _totalMs += milliseconds;
                    _maxMs = Math.Max(_maxMs, milliseconds);
                    break;
                case JobOutcome.Courtesy: _courtesy++; break;
                case JobOutcome.ModelError: _modelErrors++; _courtesy++; break;
                case JobOutcome.NotSent: _notSent++; break;
            }
        }
    }

    public void RecordToolRun(string tool, bool isError)
    {
        lock (_lock)
        {
            var current = _tools.GetValueOrDefault(tool) ?? new ToolCount(0, 0);
            _tools[tool] = new ToolCount(current.Runs + 1, current.Errors + (isError ? 1 : 0));
        }
    }

    /// <summary>Il modello ha dichiarato un'azione senza farla e si è fatto il secondo tentativo.</summary>
    public void RecordSecondAttempt() { lock (_lock) _secondAttempts++; }

    /// <summary>Anche il secondo tentativo ha dichiarato un'azione falsa: il controllo si è arreso.</summary>
    public void RecordFalseConfirmation() { lock (_lock) _falseConfirmations++; }

    public RuntimeSnapshot Snapshot()
    {
        lock (_lock)
            return new RuntimeSnapshot(StartedAt, _answers, _answers == 0 ? 0 : (double)_totalMs / _answers, _maxMs, _courtesy, _modelErrors, _notSent,
                _secondAttempts, _falseConfirmations, new Dictionary<string, ToolCount>(_tools));
    }
}

/// <summary>Una chat non registrata che ha scritto da poco: serve solo a proporla nel dialogo «Aggiungi chat».</summary>
public sealed record SeenChat(string ChatId, string? Name, DateTimeOffset LastSeen);

/// <summary>
/// Le ultime chat non registrate che hanno scritto (al massimo 20), SOLO id e nome, SOLO in memoria: spariscono al riavvio.
/// Il testo dei messaggi delle chat non registrate non si salva e qui non entra mai.
/// </summary>
public sealed class SeenChats
{
    public const int Max = 20;

    private readonly object _lock = new();
    private readonly Dictionary<string, SeenChat> _chats = [];

    public void Record(string chatId, string? name)
    {
        lock (_lock)
        {
            // il nome già noto non si perde se questa volta non c'è (un gruppo non ha il nome del mittente)
            var known = _chats.GetValueOrDefault(chatId)?.Name;
            _chats[chatId] = new SeenChat(chatId, string.IsNullOrWhiteSpace(name) ? known : name.Trim(), DateTimeOffset.UtcNow);
            while (_chats.Count > Max)
                _chats.Remove(_chats.MinBy(pair => pair.Value.LastSeen).Key);
        }
    }

    /// <summary>Dalla più recente.</summary>
    public IReadOnlyList<SeenChat> Recent()
    {
        lock (_lock)
            return _chats.Values.OrderByDescending(chat => chat.LastSeen).ToList();
    }

    public bool Contains(string chatId)
    {
        lock (_lock)
            return _chats.ContainsKey(chatId);
    }

    public void Forget(string chatId)
    {
        lock (_lock)
            _chats.Remove(chatId);
    }
}

/// <summary>
/// Il semaforo dei lavori: il lavoratore ci passa per ogni risposta; la dashboard lo prende per cambiare il modello, e allora i lavori aspettano
/// (nessuna risposta parte mentre LM Studio scarica e ricarica).
/// </summary>
public sealed class WorkGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>Vero se qualcuno ci sta lavorando adesso (un lavoro in corso o un cambio di modello).</summary>
    public bool IsBusy => _semaphore.CurrentCount == 0;

    /// <summary>Aspetta il proprio turno; si libera con Dispose.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellation = default)
    {
        await _semaphore.WaitAsync(cancellation);
        return new Releaser(_semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
        }
    }
}
