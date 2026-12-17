// Le operazioni della dashboard sui promemoria: lo storico di tutte le chat (con filtri) e l'annullamento.

using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

/// <summary>Un promemoria con il nome della sua chat (per mostrarlo nella tabella).</summary>
public sealed record ReminderRow(Reminder Reminder, string ChatLabel);

/// <summary>Un conteggio per stato.</summary>
public sealed record ReminderCounts(int Total, int Pending, int Sent, int Failed, int Cancelled);

public sealed class ReminderAdmin(IDbContextFactory<ErenDb> dbFactory, ReminderService service, ILogger<ReminderAdmin> logger)
{
    public const int PageSize = 25;

    /// <summary>
    /// Una pagina di promemoria, con i filtri facoltativi per chat e per stato. In cima quelli in attesa (dal più vicino),
    /// poi gli altri dal più recente.
    /// </summary>
    public async Task<(List<ReminderRow> Rows, int Total)> ListAsync(string? chatId, string? status, int page, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var query = from r in db.Reminders.AsNoTracking()
                    join c in db.Chats.AsNoTracking() on r.ChatId equals c.ChatId
                    where (chatId == null || r.ChatId == chatId) && (status == null || r.Status == status)
                    select new { Reminder = r, c.Name };

        var total = await query.CountAsync(cancellation);
        var rows = await query
            .OrderBy(x => x.Reminder.Status == ReminderStatus.Pending ? 0 : 1)
            .ThenBy(x => x.Reminder.Status == ReminderStatus.Pending ? x.Reminder.RemindAt : -x.Reminder.RemindAt)
            .ThenBy(x => x.Reminder.Id)
            .Skip(Math.Max(0, page) * PageSize).Take(PageSize)
            .ToListAsync(cancellation);
        return (rows.Select(x => new ReminderRow(x.Reminder, x.Name ?? x.Reminder.ChatId)).ToList(), total);
    }

    /// <summary>Quanti promemoria per stato (di una chat, o di tutte).</summary>
    public async Task<ReminderCounts> CountsAsync(string? chatId = null, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var byStatus = await db.Reminders.AsNoTracking().Where(r => chatId == null || r.ChatId == chatId)
            .GroupBy(r => r.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Status, g => g.Count, cancellation);
        int Of(string status) => byStatus.GetValueOrDefault(status);
        return new ReminderCounts(byStatus.Values.Sum(), Of(ReminderStatus.Pending), Of(ReminderStatus.Sent), Of(ReminderStatus.Failed), Of(ReminderStatus.Cancelled));
    }

    /// <summary>Annulla un promemoria in attesa (uno già inviato, saltato o annullato non si tocca) e sveglia il servizio.</summary>
    public async Task<AdminResult> CancelAsync(long id, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var reminder = await db.Reminders.SingleOrDefaultAsync(r => r.Id == id, cancellation);
        if (reminder is null)
            return AdminResult.Fail("Il promemoria non esiste più.");
        if (reminder.Status != ReminderStatus.Pending)
            return AdminResult.Fail("Si possono annullare solo i promemoria in attesa.");

        reminder.Status = ReminderStatus.Cancelled;
        await db.SaveChangesAsync(cancellation);
        service.Notify(); // il prossimo promemoria da inviare potrebbe essere un altro
        logger.LogInformation("Promemoria annullato dalla dashboard: chat={ChatId} id={ReminderId}", reminder.ChatId, id);
        return AdminResult.Success("Promemoria annullato.");
    }
}
