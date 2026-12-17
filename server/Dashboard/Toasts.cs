// Gli avvisi che compaiono in basso a destra dopo un'azione («Impostazioni salvate», «Non sono riuscito a…»). Uno per circuito (per scheda del browser).

namespace Eren.Server.Dashboard;

public sealed record Toast(long Id, string Message, bool Ok);

public sealed class Toasts
{
    private readonly object _lock = new();
    private readonly List<Toast> _items = [];
    private long _counter;

    public event Action? Changed;

    public IReadOnlyList<Toast> Items
    {
        get { lock (_lock) return _items.ToList(); }
    }

    /// <summary>Mostra un avviso per qualche secondo (di più se è un errore).</summary>
    public void Show(string message, bool ok = true)
    {
        Toast toast;
        lock (_lock)
        {
            toast = new Toast(++_counter, message, ok);
            _items.Add(toast);
        }
        Changed?.Invoke();
        _ = Task.Delay(ok ? 4000 : 8000).ContinueWith(_ =>
        {
            lock (_lock)
                _items.Remove(toast);
            Changed?.Invoke();
        });
    }

    public void Show(AdminResult result) => Show(result.Message, result.Ok);
}
