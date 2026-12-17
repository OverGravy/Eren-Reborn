// Lo stato del sistema per la dashboard (barra laterale, Home, Modello): il bridge, LM Studio, il modello e la coda. Si calcola al massimo ogni 5 secondi,
// qualunque sia il numero di schede aperte, così la dashboard non bombarda il bridge e LM Studio.

using System.Threading.Channels;

namespace Eren.Server.Dashboard;

public sealed record SystemSnapshot(BridgeHealth Bridge, LmStatus Lm, string Model, bool ModelLoaded, int Queue, bool Busy, DateTimeOffset At);

public sealed class SystemStatus(BridgeClient bridge, LmStudio lmStudio, ModelSelection selection, Channel<ReplyJob> queue, WorkGate gate)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SystemSnapshot? _last;

    public async Task<SystemSnapshot> GetAsync(CancellationToken cancellation = default)
    {
        if (_last is { } fresh && DateTimeOffset.UtcNow - fresh.At < CacheFor)
            return Live(fresh);

        await _lock.WaitAsync(cancellation);
        try
        {
            if (_last is { } again && DateTimeOffset.UtcNow - again.At < CacheFor)
                return Live(again);

            var health = bridge.GetHealthAsync(cancellation);
            var lm = lmStudio.GetStatusAsync(cancellation);
            await Task.WhenAll(health, lm);
            _last = Build(await health, await lm);
            return _last;
        }
        finally
        {
            _lock.Release();
        }
    }

    // la coda e il lavoro in corso cambiano di continuo: si leggono sempre al momento, il resto può avere fino a 5 secondi
    private SystemSnapshot Live(SystemSnapshot snapshot) => snapshot with { Model = selection.Name, Queue = queue.Reader.Count, Busy = gate.IsBusy };

    private SystemSnapshot Build(BridgeHealth bridgeHealth, LmStatus lm) => new(
        bridgeHealth, lm, selection.Name,
        ModelLoaded: lm.Loaded.Any(id => string.Equals(id.Split('@')[0], selection.Name.Split('@')[0], StringComparison.OrdinalIgnoreCase)),
        Queue: queue.Reader.Count, Busy: gate.IsBusy, At: DateTimeOffset.UtcNow);
}
