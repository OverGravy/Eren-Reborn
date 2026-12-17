// I numeri della Home, presi dal database (quindi restano anche dopo un riavvio): messaggi ricevuti e risposte di Eren per oggi, 7 giorni e in totale,
// un conteggio per giorno, i promemoria per stato e le chat più attive. I contatori «dall'avvio» (tempi, strumenti usati...) sono in RuntimeStats.
// I giorni sono i giorni di Roma. Il testo dei messaggi non si legge mai: solo quanti sono e di chi.

using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

/// <summary>Messaggi ricevuti e risposte di Eren in un giorno (di Roma).</summary>
public sealed record DayCount(DateOnly Day, int Received, int Answers);

/// <summary>Le chat più attive: quante chat registrate e quanti messaggi nei 7 giorni.</summary>
public sealed record TopChat(Chat Chat, int Messages);

public sealed record HomeStats(
    int Chats, int Groups, int Privates,
    int Received, int ReceivedToday, int ReceivedWeek,
    int Answers, int AnswersToday, int AnswersWeek,
    int SentReminders,
    ReminderCounts Reminders,
    IReadOnlyList<DayCount> Days,
    IReadOnlyList<TopChat> TopChats);

public sealed class StatsService(IDbContextFactory<ErenDb> dbFactory, TimeProvider clock)
{
    public const int ChartDays = 14;

    public async Task<HomeStats> GetAsync(CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);

        // l'inizio di oggi a Roma, in secondi Unix UTC (l'ora legale la gestisce il fuso)
        var today = DateOnly.FromDateTime(RomeTime.ToRome(clock.GetUtcNow()).DateTime);
        long StartOf(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), RomeTime.Zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue))).ToUnixTimeSeconds();
        var startToday = StartOf(today);
        var startWeek = StartOf(today.AddDays(-6));
        var startChart = StartOf(today.AddDays(-(ChartDays - 1)));

        // le «risposte» sono i messaggi del bot che non sono promemoria inviati
        var received = db.Messages.AsNoTracking().Where(m => !m.FromBot);
        var answers = db.Messages.AsNoTracking().Where(m => m.FromBot && !m.Body.StartsWith(ReminderService.MessagePrefix));

        // i messaggi dei giorni del grafico: solo tempo e chi li ha scritti
        var recent = await db.Messages.AsNoTracking().Where(m => m.Timestamp >= startChart)
            .Select(m => new { m.Timestamp, m.FromBot, IsReminder = m.Body.StartsWith(ReminderService.MessagePrefix) }).ToListAsync(cancellation);
        var days = Enumerable.Range(0, ChartDays).Select(offset => today.AddDays(-(ChartDays - 1) + offset)).Select(day =>
        {
            var from = StartOf(day);
            var to = StartOf(day.AddDays(1));
            var inDay = recent.Where(m => m.Timestamp >= from && m.Timestamp < to).ToList();
            return new DayCount(day, inDay.Count(m => !m.FromBot), inDay.Count(m => m.FromBot && !m.IsReminder));
        }).ToList();

        var chats = await db.Chats.AsNoTracking().ToListAsync(cancellation);
        var week = await db.Messages.AsNoTracking().Where(m => m.Timestamp >= startWeek).GroupBy(m => m.ChatId)
            .Select(g => new { ChatId = g.Key, Count = g.Count() }).ToListAsync(cancellation);
        var top = week.Join(chats, w => w.ChatId, c => c.ChatId, (w, c) => new TopChat(c, w.Count)).OrderByDescending(t => t.Messages).Take(5).ToList();

        var reminderCounts = await db.Reminders.AsNoTracking().GroupBy(r => r.Status).Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Status, g => g.Count, cancellation);
        int Reminders(string status) => reminderCounts.GetValueOrDefault(status);

        return new HomeStats(
            Chats: chats.Count, Groups: chats.Count(c => c.Kind == "group"), Privates: chats.Count(c => c.Kind == "private"),
            Received: await received.CountAsync(cancellation),
            ReceivedToday: await received.CountAsync(m => m.Timestamp >= startToday, cancellation),
            ReceivedWeek: await received.CountAsync(m => m.Timestamp >= startWeek, cancellation),
            Answers: await answers.CountAsync(cancellation),
            AnswersToday: await answers.CountAsync(m => m.Timestamp >= startToday, cancellation),
            AnswersWeek: await answers.CountAsync(m => m.Timestamp >= startWeek, cancellation),
            SentReminders: Reminders(ReminderStatus.Sent),
            Reminders: new ReminderCounts(reminderCounts.Values.Sum(), Reminders(ReminderStatus.Pending), Reminders(ReminderStatus.Sent), Reminders(ReminderStatus.Failed), Reminders(ReminderStatus.Cancelled)),
            Days: days,
            TopChats: top);
    }
}
