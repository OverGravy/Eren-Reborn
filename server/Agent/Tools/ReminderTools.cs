// Gli strumenti dei promemoria: create_reminder e cancel_reminder (l'elenco non è uno strumento: sta nel prompt, vedi "Promemoria in attesa" in Prompts.cs).
// Il modello dà SOLO testo e momento dell'evento (o il numero da annullare): la chat la decide il codice, l'ora dell'avviso la calcola il codice.

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace Eren.Server.Tools;

public sealed record CreateReminderArgs
{
    [Description("Cosa ricordare: una frase breve, senza l'orario. Un eventuale link o indirizzo va copiato identico")]
    [StringLength(200, MinimumLength = 1)]
    public required string Text { get; init; }

    [Description("Quando c'è l'EVENTO, in ora di Roma, formato AAAA-MM-GGTHH:MM (per esempio 2026-12-19T20:30). Ometti se usi in_minutes")]
    public string? When { get; init; }

    [Description("Tra quanti minuti c'è l'evento ('tra mezz'ora' = 30, 'tra 2 ore' = 120). Ometti se usi when")]
    [Range(1, 525600)]
    public int? InMinutes { get; init; }

    [Description("Quanti minuti PRIMA dell'evento avvisare, SOLO se l'utente chiede un anticipo ('un'ora prima' = 60). L'ora dell'evento resta quella vera: non sottrarre tu l'anticipo")]
    [Range(0, 1440)]
    public int? MinutesBefore { get; init; }
}

public sealed class CreateReminderTool(IDbContextFactory<ErenDb> dbFactory, ReminderService reminders, TimeProvider clock) : Tool<CreateReminderArgs>
{
    public const int MaxPendingPerChat = 20;  // promemoria in attesa per chat
    public const int MaxDays = 365;           // quanto lontano può essere l'evento

    private static readonly string[] WhenFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"];

    public override string Name => "create_reminder";
    public override string Description => "Crea un promemoria in questa chat: all'ora giusta il bot scrive il testo nella chat";

    public override ToolSignals Signals { get; } = new(
        Strong: ["ricordami", "ricordaci", "ricordarmi", "ricordarci", "ricordati", "promemoria", "avvisami", "avvisaci", "avvertimi", "svegliami", "sveglia",
                 "non farmi dimenticare", "non farci dimenticare", "segnami", "appuntati"],
        Weak: ["domani", "dopodomani", "stasera", "stanotte", "stamattina", "lunedi", "martedi", "mercoledi", "giovedi", "venerdi", "sabato", "domenica",
               "tra un ora", "tra mezz ora", "alle", "minuti", "http", "link"],
        Effect: ToolEffect.Write);

    // come dichiarerebbe di averlo creato (conferme false). Non ci sono i plurali ("promemoria creati"): servirebbero a un elenco, che non è una creazione
    public override ToolClaims Claims { get; } = new(
        Objects: ["promemoria", "sveglia", "avviso"],
        Verbs:
        [
            "creato", "impostato", "messo", "fissato", "aggiunto", "segnato", "salvato", "registrato",   // passato e cambio di stato
            "creata", "impostata", "messa", "fissata", "aggiunta", "segnata", "salvata", "registrata",   // al femminile ("sveglia impostata"): i plurali no, potrebbero essere un elenco
            "creo", "imposto", "metto", "fisso", "aggiungo", "segno", "salvo",                           // presente
            "creero", "impostero", "mettero", "fissero", "aggiungero",                                   // futuro
            "creando", "impostando", "mettendo", "fissando", "aggiungendo", "salvando",                  // gerundio ("Creando ora il promemoria...")
        ],
        // "ti ricordo di chiamare Luca" è una promessa; "ti ricordo che sabato c'è la cena" è un'informazione e non c'è
        Promises: ["ti avviso", "ti avvisero", "ti ricordero", "ti ricordo di", "ti scrivero", "vi avviso", "vi avvisero", "vi ricordero", "vi ricordo di", "vi scrivero",
                   "riceverai un avviso", "riceverai un promemoria", "riceverete un avviso", "riceverete un promemoria"],
        GiveUp: "Non sono riuscito a creare il promemoria. Riprova scrivendo cosa, il giorno e l'ora, per esempio «ricordami domani alle 15 di chiamare Luca».");

    protected override async Task<ToolResult> RunAsync(ToolContext context, CreateReminderArgs args, CancellationToken cancellation)
    {
        var text = args.Text.ReplaceLineEndings(" ").Trim(); // una riga sola
        if (text.Length == 0)
            return ToolResult.Error("il testo del promemoria è vuoto");

        // QUANDO c'è l'evento: o una data e un'ora, o "tra N minuti" (lo calcola il codice, il modello non fa conti)
        if ((args.When is null) == (args.InMinutes is null))
            return ToolResult.Error("indica quando: o 'when' (data e ora) oppure 'in_minutes' (tra quanti minuti), uno solo dei due");

        var now = clock.GetUtcNow();
        DateTimeOffset eventAt;
        if (args.InMinutes is { } minutes)
            eventAt = now.AddMinutes(minutes);
        else if (!TryParseRome(args.When!, out eventAt, out var whenError))
            return ToolResult.Error(whenError);

        if (eventAt <= now)
            return ToolResult.Error("l'evento è nel passato: indica un momento futuro (data e ora di adesso: " + RomeTime.Describe(now) + ")");
        if (eventAt > now.AddDays(MaxDays))
            return ToolResult.Error($"l'evento è troppo lontano (massimo {MaxDays} giorni)");

        // QUANDO avvisare: l'anticipo richiesto, altrimenti quello della chat. Se è già passato (evento troppo vicino) si avvisa all'ora dell'evento
        var lead = args.MinutesBefore ?? context.Chat.ReminderLeadMinutes;
        var remindAt = eventAt.AddMinutes(-lead);
        if (remindAt <= now)
            remindAt = eventAt;

        var eventSeconds = eventAt.ToUnixTimeSeconds();
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var pending = db.Reminders.Where(r => r.ChatId == context.Chat.ChatId && r.Status == ReminderStatus.Pending); // SOLO questa chat

        if (await pending.AnyAsync(r => r.Text == text && r.EventAt == eventSeconds, cancellation))
            return ToolResult.Ok($"Esiste già un promemoria identico: «{text}», evento {RomeTime.Describe(eventAt)}. Non ne ho creato un altro.");
        if (await pending.CountAsync(cancellation) >= MaxPendingPerChat)
            return ToolResult.Error($"in questa chat ci sono già {MaxPendingPerChat} promemoria in attesa: bisogna annullarne qualcuno prima di crearne altri");

        db.Reminders.Add(new Reminder
        {
            ChatId = context.Chat.ChatId, // lo decide il codice: il modello non può scegliere la chat
            Text = text,
            EventAt = eventSeconds,
            RemindAt = remindAt.ToUnixTimeSeconds(),
            Status = ReminderStatus.Pending,
        });
        await db.SaveChangesAsync(cancellation);
        reminders.Notify(); // sveglia il servizio: potrebbe dormire fino a un'ora successiva

        var notice = remindAt == eventAt ? "all'ora dell'evento" : $"{RomeTime.Describe(remindAt)} ({(int)(eventAt - remindAt).TotalMinutes} minuti prima)";
        return ToolResult.Ok($"Promemoria creato: «{text}». Evento: {RomeTime.Describe(eventAt)}. Avviso: {notice}.");
    }

    /// <summary>Legge "AAAA-MM-GGTHH:MM" come ora di Roma (senza fuso scritto: il modello non deve fare conti sul fuso).</summary>
    private static bool TryParseRome(string when, out DateTimeOffset eventAt, out string error)
    {
        eventAt = default;
        if (!DateTime.TryParseExact(when.Trim(), WhenFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            error = "'when' non è valido: usa il formato AAAA-MM-GGTHH:MM, ora di Roma, senza fuso (per esempio 2026-12-19T20:30)";
            return false;
        }
        if (RomeTime.Zone.IsInvalidTime(local))
        {
            error = "quell'ora non esiste (cambio dell'ora legale): scegli un altro orario";
            return false;
        }
        eventAt = new DateTimeOffset(local, RomeTime.Zone.GetUtcOffset(local));
        error = "";
        return true;
    }

}

public sealed record CancelReminderArgs
{
    [Description("Il numero del promemoria da annullare: quello tra parentesi quadre in \"Promemoria in attesa\". Ometti se annulli tutti")]
    [Range(1, long.MaxValue)]
    public long? Id { get; init; }

    [Description("true per annullare TUTTI i promemoria in attesa di questa chat, solo se l'utente lo chiede esplicitamente. Ometti se annulli uno solo")]
    public bool? All { get; init; }
}

public sealed class CancelReminderTool(IDbContextFactory<ErenDb> dbFactory, ReminderService reminders) : Tool<CancelReminderArgs>
{
    public override string Name => "cancel_reminder";
    public override string Description => "Annulla uno o tutti i promemoria in attesa di questa chat";

    // Uno strumento che toglie qualcosa si offre SOLO con un segnale forte nel messaggio: i segnali deboli non servono (e non si userebbero)
    public override ToolSignals Signals { get; } = new(
        Strong: ["annulla", "annullare", "annullami", "annullo", "annulli", "cancella", "cancellare", "cancellami", "cancello", "cancelli",
                 "elimina", "eliminare", "elimino", "elimini", "togli", "togliere", "tolgo", "rimuovi", "rimuovere", "rimuovo",
                 "non serve piu", "non mi serve piu"], // anche "annullo" e "annulli": sono le parole di una domanda del bot ("Vuoi che annulli…?")
        Weak: [],
        Effect: ToolEffect.Destroy);

    public override ToolClaims Claims { get; } = new(
        Objects: ["promemoria", "sveglia", "avviso"],
        Verbs:
        [
            "annullato", "cancellato", "eliminato", "tolto", "rimosso",   // passato e cambio di stato
            "annullata", "cancellata", "eliminata", "tolta", "rimossa",   // al femminile ("sveglia annullata")
            "annullati", "cancellati", "eliminati", "tolti", "rimossi",   // al plurale ("Annullati i promemoria!"): per annullare è naturale, e non è un elenco
            "annullo", "cancello", "elimino", "tolgo", "rimuovo",         // presente
            "annullero", "cancellero", "eliminero", "togliero", "rimuovero", // futuro
            "annullando", "cancellando", "eliminando", "togliendo", "rimuovendo", // gerundio ("Annullando ora il promemoria...")
        ],
        // senza oggetto: "Annullati tutti!", "Fatto, annullato tutto"
        Promises: ["annullati tutti", "annullato tutto", "cancellati tutti", "cancellato tutto", "eliminati tutti", "eliminato tutto", "tolti tutti", "tolto tutto",
                   "tutti annullati", "tutto annullato", "tutti cancellati", "tutto cancellato", "tutti eliminati", "tutto eliminato"],
        GiveUp: "Non sono riuscito ad annullare il promemoria. Riprova dicendo quale, per esempio «annulla il promemoria della cena», oppure «annulla tutti i promemoria».");

    protected override async Task<ToolResult> RunAsync(ToolContext context, CancelReminderArgs args, CancellationToken cancellation)
    {
        var all = args.All == true;
        if ((args.Id is null) == !all)
            return ToolResult.Error("indica quale annullare: o 'id' (il numero tra parentesi quadre) oppure 'all' = true per tutti, uno solo dei due");

        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        // SOLO i promemoria in attesa di QUESTA chat: l'id di un'altra chat o di uno già inviato non si trova (e non si dice che esiste)
        var pending = db.Reminders.Where(r => r.ChatId == context.Chat.ChatId && r.Status == ReminderStatus.Pending);

        if (all)
        {
            var list = await pending.ToListAsync(cancellation);
            if (list.Count == 0)
                return ToolResult.Ok("Non c'è nessun promemoria in attesa in questa chat: non ho annullato niente.");
            foreach (var reminder in list)
                reminder.Status = ReminderStatus.Cancelled;
            await db.SaveChangesAsync(cancellation);
            reminders.Notify();
            return ToolResult.Ok($"Annullati {list.Count} promemoria in attesa di questa chat.");
        }

        var one = await pending.FirstOrDefaultAsync(r => r.Id == args.Id, cancellation);
        if (one is null)
            return ToolResult.Error("non c'è nessun promemoria in attesa con quel numero in questa chat (forse è già stato inviato o annullato): guarda l'elenco \"Promemoria in attesa\"");

        one.Status = ReminderStatus.Cancelled;
        await db.SaveChangesAsync(cancellation);
        reminders.Notify(); // sveglia il servizio: il prossimo promemoria da inviare potrebbe essere un altro
        return ToolResult.Ok($"Promemoria annullato: «{one.Text}» (evento {RomeTime.Describe(DateTimeOffset.FromUnixTimeSeconds(one.EventAt))}).");
    }
}
