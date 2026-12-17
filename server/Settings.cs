// Le classi di configurazione (record letti con il pattern Options da appsettings.json e appsettings.Local.json).

// Si controllano all'avvio: un valore sbagliato ferma il server con un errore chiaro


using System.ComponentModel.DataAnnotations;

namespace Eren.Server;

/// <summary> Dove si trova il bridge (usato per inviare messaggi con POST /send). </summary>
public sealed record BridgeSettings : IValidatableObject
{
    [Required, Url]
    public string Url { get; init; } = "http://127.0.0.1:3001";

    [Range(1, 60)]
    public int TimeoutSeconds { get; init; } = 15; // attesa massima di una risposta da parte del bridge

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && !uri.IsLoopback)
            yield return new ValidationResult("Bridge:Url deve essere un indirizzo locale (127.0.0.1 o localhost).");
    }
}


/// <summary>Il file SQLite. Un percorso relativo parte dalla radice del progetto, così funziona da qualunque cartella.</summary>
public sealed record DatabaseSettings
{
    [Required]
    public string Path { get; init; } = "data/eren.db";

    public string FullPath => System.IO.Path.GetFullPath(Path, ProjectPaths.Root);
}


/// <summary> Dove sta LM studio e quale modello usare. Il nome del modello non è mai scritto nel codice: va in appsettings.Local.json. </summary>
public sealed record LmStudioSettings
{

    [Required, Url]
    public string BaseUrl { get; init; } = "http://127.0.0.1:1234/v1"; // una proprietà, non un campo: il lettore delle impostazioni ignora i campi

    [Required]
    public string Model { get; init; } = "";

    [Range(5, 600)]
    public int TimeoutSeconds { get; init; } = 120; // attesa massima di una risposta (con il thinking acceso può volerci un po')

    // --- gestione di LM Studio da parte del backend (comando lms) ---
    public bool ManageLmStudio { get; init; } = true; // true: se LM Studio non è pronto, il backend lo avvia e carica il modello

    [Required]
    public string LmsCommand { get; init; } = "lms"; // se non è nel PATH, scrivi il percorso completo in appsettings.Local.json

    [Range(1024, 262144)]
    public int ContextLength { get; init; } = 8192; // token totali (prompt + messaggi + risposta)

    [Range(1, 8)]
    public int Parallel { get; init; } = 1; // richieste contemporanee: con una sola GPU resta 1

    [RegularExpression("^(off|max|0(\\.[0-9]+)?|1(\\.0+)?)$", ErrorMessage = "Gpu deve essere off, max o un numero tra 0 e 1")]
    public string Gpu { get; init; } = "max"; // quanta parte del modello va sulla scheda video
}


/// <summary>Impostazioni del bot: l'admin e, facoltativo, un elenco di chat per il PRIMO avvio (a database senza chat); poi le chat si gestiscono dalla dashboard.</summary>
public sealed record BotSettings : IValidatableObject
{
    public string? AdminChatId { get; init; }
    public string[] SeedChats { get; init; } = [];

    [Range(1, 200)]
    public int QueueLimit { get; init; } = 20; // lavori di risposta in attesa: oltre, i messaggi nuovi ricevono la frase di cortesia

    // Valori iniziali delle chat NUOVE: si copiano nella riga della chat alla creazione. Cambiarli non modifica le chat già create.
    [Required]
    public string InitialBotName { get; init; } = "Eren";

    [Required]
    public string InitialErrorReply { get; init; } = "Al momento non riesco a rispondere, riprova tra poco.";

    [Range(0, 1440)]  
    public int InitialReminderLeadMinutes { get; init; } = 30; // quanto prima dell'evento avvisare (minuti); 0 = all'ora dell'evento

    [Required]
    public string InitialPromptFile { get; init; } = "server/prompts/default_system_prompt.txt"; // relativo alla radice del progetto

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (AdminChatId is not null && ChatIds.Kind(AdminChatId) is null)
            yield return new ValidationResult("Bot:AdminChatId non è un chat_id valido (deve finire con @g.us, @s.whatsapp.net o @lid).");

        foreach (var chatId in SeedChats)
            if (ChatIds.Kind(chatId) is null)
                yield return new ValidationResult($"Bot:SeedChats contiene un chat_id non valido: {chatId}");
    }
}


/// <summary>La radice del progetto (la cartella con Eren.sln): da lì si calcolano data/ e logs/.</summary>
public static class ProjectPaths
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Eren.sln")))
                return dir.FullName;

        return Directory.GetCurrentDirectory(); // fuori dal repository: si usa la cartella corrente
    }
}