// Le impostazioni globali modificabili dalla dashboard (tabella settings: chiave e valore, entrambi testo).
// Regola di precedenza: se la chiave è nel database vince il database, altrimenti vale appsettings.json / appsettings.Local.json
// (che restano il valore di partenza). I valori stanno in memoria: leggerli è istantaneo, e scriverli aggiorna database e memoria insieme.

using Microsoft.EntityFrameworkCore;

namespace Eren.Server;

/// <summary>Le chiavi delle impostazioni: un solo posto, per non scrivere stringhe a mano in giro.</summary>
public static class SettingKeys
{
    // valori iniziali delle chat NUOVE (cambiarli non modifica le chat già create)
    public const string InitialBotName = "initial.bot_name";
    public const string InitialErrorReply = "initial.error_reply";
    public const string InitialPrompt = "initial.prompt";
    public const string InitialReminderLeadMinutes = "initial.reminder_lead_minutes";

    // istruzioni generali (se mancano valgono i file chat_rules.txt e tool_rules.txt)
    public const string ChatRules = "instructions.chat_rules";
    public const string ToolRules = "instructions.tool_rules";

    // il modello scelto dalla dashboard (se manca vale LmStudio:Model)
    public const string Model = "lm.model";

    // aspetto della dashboard
    public const string Theme = "ui.theme";       // auto | light | dark
    public const string Palette = "ui.palette";   // indigo | teal | blue | coral
}

/// <summary>I valori con cui si crea una chat nuova.</summary>
public sealed record InitialValues(string BotName, string ErrorReply, string Prompt, int ReminderLeadMinutes);

public sealed class SettingsStore(IDbContextFactory<ErenDb> dbFactory)
{
    private readonly object _lock = new();
    private Dictionary<string, string>? _values; // null = non ancora letto dal database

    /// <summary>Scatta dopo ogni modifica, con la chiave cambiata (chi ha una copia del valore la rilegge).</summary>
    public event Action<string>? Changed;

    /// <summary>Il valore della chiave, o null se non è impostata (allora vale quello di appsettings).</summary>
    public string? Get(string key)
    {
        lock (_lock)
        {
            _values ??= LoadFromDatabase();
            return _values.GetValueOrDefault(key);
        }
    }

    /// <summary>Il valore come numero intero, o null se manca o non è un numero.</summary>
    public int? GetInt(string key) => int.TryParse(Get(key), out var value) ? value : null;

    /// <summary>Scrive il valore. Con null torna al valore predefinito (la riga si toglie).</summary>
    public async Task SetAsync(string key, string? value, CancellationToken cancellation = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellation);
        var row = await db.Settings.FindAsync([key], cancellation);
        if (value is null)
        {
            if (row is not null)
                db.Settings.Remove(row);
        }
        else if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = value });
        else
            row.Value = value;
        await db.SaveChangesAsync(cancellation);

        lock (_lock)
        {
            _values ??= LoadFromDatabase();
            if (value is null)
                _values.Remove(key);
            else
                _values[key] = value;
        }
        Changed?.Invoke(key);
    }

    /// <summary>
    /// I valori con cui si crea una chat nuova: quelli della dashboard se ci sono, altrimenti quelli di appsettings
    /// (il prompt iniziale, in questo caso, è il contenuto del file indicato da Bot:InitialPromptFile).
    /// </summary>
    public InitialValues Initial(BotSettings defaults) => new(
        BotName: Get(SettingKeys.InitialBotName) ?? defaults.InitialBotName,
        ErrorReply: Get(SettingKeys.InitialErrorReply) ?? defaults.InitialErrorReply,
        Prompt: Get(SettingKeys.InitialPrompt) ?? File.ReadAllText(Path.GetFullPath(defaults.InitialPromptFile, ProjectPaths.Root)).Trim(),
        ReminderLeadMinutes: GetInt(SettingKeys.InitialReminderLeadMinutes) ?? defaults.InitialReminderLeadMinutes);

    // lettura una tantum (sincrona: sono poche righe, e così Get si può chiamare dal punto in cui si costruisce un prompt)
    private Dictionary<string, string> LoadFromDatabase()
    {
        using var db = dbFactory.CreateDbContext();
        return db.Settings.AsNoTracking().ToDictionary(setting => setting.Key, setting => setting.Value);
    }
}
