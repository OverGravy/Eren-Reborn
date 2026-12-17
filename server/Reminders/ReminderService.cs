// Il servizio che invia i promemoria all'ora giusta (un BackgroundService, come il ReplyWorker).
// Il DATABASE è la fonte di verità: il servizio non tiene sveglie in memoria. Ripete sempre lo stesso giro:
//   1. legge il promemoria 'pending' con l'ora d'avviso più vicina;
//   2. se è nel futuro, aspetta fino a quell'ora (o finché qualcuno lo sveglia con Notify: un promemoria nuovo o annullato) e ricomincia;
//   3. se è ora, lo invia con /send e lo segna 'sent';
//   4. se il bridge è spento, riprova ogni 30 secondi; dopo 1 ora dall'ora d'avviso lo segna 'failed'.
// L'ora la dà un TimeProvider (quello vero in produzione, uno finto nei test).

using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

public sealed class ReminderService(IDbContextFactory<ErenDb> dbFactory, BridgeClient bridge, TimeProvider clock, 
ILogger<ReminderService> logger): BackgroundService
{
    
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30); // ogni quanto riprovare se l'invio non riesce
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(1); // oltre questo ritardo dall'ora d'avviso il promemoria diventa "failed"
    /// <summary>L'inizio di ogni messaggio di promemoria (le statistiche della dashboard distinguono così i promemoria dalle risposte).</summary>
    public const string MessagePrefix = "⏰ Promemoria:";

    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5); // anche se non c'è niente da fare, si rilegge il dtaabse almeno ogni 5 minutui 
    private static readonly TimeZoneInfo Rome = TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome");
    private static readonly CultureInfo Italian = new("it-IT");

    // il segnale di risveglio: Notify lo compila, il ciclo ne crea uno nuovo a ogni giro 
    private TaskCompletionSource _wake = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Chi crea o annulla un promemoria lo chiama: il servizio si sveglia e rilegge il database (senza, aspetterebbe fino all'ora che aveva calcolato).</summary>
    public void Notify() => _wake.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            // il segnale si crea prima di leggere il db: un Notify arruvato mentre si legge non si perde mai
            var wake = _wake = NewSignal();

            TimeSpan wait;

            try
            {
                wait = await ProcessDueAsync(stopping);
            }catch(OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }catch (Exception error)
            {
                // un errore (per esempio il database occupato) non deve fermare i promemoria per sempre: si riprova tra poco
                logger.LogError(error, "Errore nel servizio dei promemoria: riprovo tra {Seconds} secondi", RetryEvery.TotalSeconds);
                wait = RetryEvery;
            }

            // si aspetta l'ora giusta oppure il risveglio, il primo dei due
            using var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            await Task.WhenAny(wake.Task, Task.Delay(wait, clock, delayCancel.Token));
            await delayCancel.CancelAsync(); // chi è arrivato per secondo non serve più (libera il timer)
        }
    }

    /// <summary>
    /// Invia tutti i promemoria già scaduti, uno alla volta, e restituisce quanto aspettare prima del prossimo giro
    /// (fino al prossimo promemoria, al massimo MaxWait; RetryEvery se un invio non è riuscito).
    /// </summary>
    public async Task<TimeSpan> ProcessDueAsync(CancellationToken cancellation)
    {
        while (true)
        {
            // un contesto NUOVO a ogni giro: così si vedono sempre i dati aggiornati (per esempio un promemoria annullato nel frattempo)
            await using var db = await dbFactory.CreateDbContextAsync(cancellation);
            var now = clock.GetUtcNow().ToUnixTimeSeconds();

            // ottiene il prossimo da aspettare
            var next = await db.Reminders
                .Where(r => r.Status == ReminderStatus.Pending)
                .OrderBy(r => r.RemindAt).ThenBy(r => r.Id)
                .FirstOrDefaultAsync(cancellation);

            // se non ce ne è uno addormento per il maxwait
            if (next is null)
                return MaxWait; // niente in attesa: aspetto un risveglio (o 5 minuti)

            // CALCOLO IL TEMPO 
            if (next.RemindAt > now)
                return TimeSpan.FromSeconds(Math.Min(next.RemindAt - now, MaxWait.TotalSeconds)); // non è ancora ora

            // è ora (o è passata): se è scaduto da troppo (server spento a lungo) non si invia più
            var late = TimeSpan.FromSeconds(now - next.RemindAt);
            if (late > GiveUpAfter)
            {
                next.Status = ReminderStatus.Failed;
                await db.SaveChangesAsync(cancellation);
                logger.LogWarning("Promemoria non inviato, scaduto da troppo: chat={ChatId} id={ReminderId} ritardo={Minutes} minuti", next.ChatId, next.Id, (int)late.TotalMinutes);
                continue;
            }

            var text = Compose(next, now);
            SentMessage sent;
            try
            {
                // reale spedizione al bridge del messaggio con l promemroia 
                sent = await bridge.SendAsync(next.ChatId, text, replyToMessageId: null, cancellation); // i promemoria non citano
            }
            catch (BridgeException error)
            {
                logger.LogWarning("Promemoria non inviato (riprovo): chat={ChatId} id={ReminderId} codice={Status}", next.ChatId, next.Id, error.StatusCode);
                return RetryEvery;
            }

            // inviato: si segna e si salva come messaggio del bot (con l'id vero di WhatsApp), come ogni altra risposta
            next.Status = ReminderStatus.Sent;
            db.Messages.Add(new Message
            {
                MessageId = sent.MessageId ?? "bot-" + Guid.NewGuid().ToString("N"),
                ChatId = next.ChatId,
                SenderId = null, // null = messaggio del bot
                Body = text,
                Timestamp = now,
                FromBot = true,
            });
            await db.SaveChangesAsync(cancellation);
            logger.LogInformation("Promemoria inviato: chat={ChatId} id={ReminderId} ritardo={Seconds} s", next.ChatId, next.Id, now - next.RemindAt);
        }
    }


    /// <summary>Il testo del messaggio: il promemoria e, se l'evento è più avanti, quando c'è (oggi, domani o il giorno e la data).</summary>
    // Il promemoria non lo riscrive il modello quando scade: lo manda il codice, così non serve la GPU all'ora dell'avviso
    private static string Compose(Reminder reminder, long now)
    {
        var text = $"{MessagePrefix} {reminder.Text}";
        if (reminder.EventAt - now <= 60)
            return text; // l'evento è adesso: inutile dire quando

        var eventTime = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(reminder.EventAt), Rome);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(now), Rome).Date;
        var longDate = eventTime.ToString("dddd d MMMM", Italian);           // "sabato 19 dicembre"
        var day = eventTime.Date == today ? "Oggi"
            : eventTime.Date == today.AddDays(1) ? "Domani"
            : char.ToUpper(longDate[0]) + longDate[1..];                      // "Sabato 19 dicembre"
        return $"{text}\n{day} alle {eventTime:HH:mm}";
    }

}