// Le operazioni della dashboard sulle impostazioni globali: i valori delle chat nuove, le istruzioni generali (con il "ripristina predefinito") e l'aspetto.
// Come per ChatAdmin, le regole stanno QUI e non nelle pagine, così si provano con i test.

using Eren.Server.Tools;
using Microsoft.Extensions.Options;

namespace Eren.Server.Dashboard;

public sealed class SettingsAdmin(SettingsStore settings, Prompts prompts, IEnumerable<ITool> tools, IOptions<BotSettings> bot, ILogger<SettingsAdmin> logger)
{
    public const int MaxChatRules = 8000;
    public const int MaxToolRules = 40000;

    // ---- valori delle chat nuove ----

    public InitialValues Initial() => settings.Initial(bot.Value);

    /// <summary>Salva i valori con cui si creeranno le chat NUOVE (quelle già registrate non cambiano). Stessi limiti dei campi di una chat.</summary>
    public async Task<AdminResult> SaveInitialAsync(InitialValues values, CancellationToken cancellation = default)
    {
        var check = new ChatEdit("valori@g.us", null, "name", values.BotName, values.Prompt, values.ErrorReply, values.ReminderLeadMinutes);
        if (ChatAdmin.Validate(check) is { } problem)
            return AdminResult.Fail(problem);

        await settings.SetAsync(SettingKeys.InitialBotName, values.BotName.Trim(), cancellation);
        await settings.SetAsync(SettingKeys.InitialErrorReply, values.ErrorReply.Trim(), cancellation);
        await settings.SetAsync(SettingKeys.InitialPrompt, values.Prompt.Trim(), cancellation);
        await settings.SetAsync(SettingKeys.InitialReminderLeadMinutes, values.ReminderLeadMinutes.ToString(), cancellation);
        logger.LogInformation("Valori delle chat nuove modificati dalla dashboard");
        return AdminResult.Success("Salvato: valgono per le chat che aggiungerai da ora. Le chat già registrate restano com'erano.");
    }

    // ---- istruzioni generali ----

    /// <summary>Il testo in uso adesso (quello della dashboard, o il file di partenza) e se è personalizzato.</summary>
    public (string Text, bool Custom) ChatRules() => Current(SettingKeys.ChatRules, prompts.DefaultChatRules);

    public (string Text, bool Custom) ToolRules() => Current(SettingKeys.ToolRules, prompts.DefaultToolRules);

    public string DefaultChatRules => prompts.DefaultChatRules;
    public string DefaultToolRules => prompts.DefaultToolRules;

    /// <summary>I nomi degli strumenti: ognuno vuole le sezioni «nome piene» e «nome breve» nelle regole.</summary>
    public IReadOnlyList<string> ToolNames => tools.Select(t => t.Name).ToList();

    public async Task<AdminResult> SaveChatRulesAsync(string text, CancellationToken cancellation = default)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0)
            return AdminResult.Fail("Le regole generali non possono essere vuote (per tornare a quelle di partenza usa «Ripristina»).");
        if (text.Length > MaxChatRules)
            return AdminResult.Fail($"Le regole generali sono troppo lunghe (massimo {MaxChatRules} caratteri): ogni parola costa spazio nel contesto del modello.");
        return await SaveInstructionAsync(SettingKeys.ChatRules, text, prompts.DefaultChatRules, "Regole generali salvate: valgono dal prossimo messaggio.", cancellation);
    }

    public async Task<AdminResult> SaveToolRulesAsync(string text, CancellationToken cancellation = default)
    {
        text = (text ?? "").Trim();
        if (text.Length > MaxToolRules)
            return AdminResult.Fail($"Le regole degli strumenti sono troppo lunghe (massimo {MaxToolRules} caratteri).");
        if (Prompts.ValidateToolRules(text, ToolNames) is { } problem)
            return AdminResult.Fail(problem);
        return await SaveInstructionAsync(SettingKeys.ToolRules, text, prompts.DefaultToolRules, "Regole degli strumenti salvate: valgono dal prossimo messaggio.", cancellation);
    }

    public async Task<AdminResult> RestoreChatRulesAsync(CancellationToken cancellation = default)
    {
        await settings.SetAsync(SettingKeys.ChatRules, null, cancellation);
        logger.LogInformation("Regole generali ripristinate al testo di partenza dalla dashboard");
        return AdminResult.Success("Regole generali ripristinate al testo di partenza.");
    }

    public async Task<AdminResult> RestoreToolRulesAsync(CancellationToken cancellation = default)
    {
        await settings.SetAsync(SettingKeys.ToolRules, null, cancellation);
        logger.LogInformation("Regole degli strumenti ripristinate al testo di partenza dalla dashboard");
        return AdminResult.Success("Regole degli strumenti ripristinate al testo di partenza.");
    }

    // un testo identico a quello di partenza non è una personalizzazione: si toglie la riga, così se il file cambia (aggiornamento) il bot lo segue
    private async Task<AdminResult> SaveInstructionAsync(string key, string text, string defaultText, string success, CancellationToken cancellation)
    {
        var same = string.Equals(text.ReplaceLineEndings("\n"), defaultText.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        await settings.SetAsync(key, same ? null : text, cancellation);
        logger.LogInformation("Istruzioni generali modificate dalla dashboard: {Key} ({Length} caratteri)", key, text.Length);
        return AdminResult.Success(success);
    }

    private (string, bool) Current(string key, string defaultText) =>
        settings.Get(key) is { } custom ? (custom, true) : (defaultText, false);

    // ---- aspetto ----

    public async Task<AdminResult> SaveLookAsync(string theme, string palette, CancellationToken cancellation = default)
    {
        if (!Look.Themes.Contains(theme) || !Look.Palettes.Contains(palette))
            return AdminResult.Fail("Tema o palette non valida.");
        await settings.SetAsync(SettingKeys.Theme, theme, cancellation);
        await settings.SetAsync(SettingKeys.Palette, palette, cancellation);
        return AdminResult.Success("Aspetto salvato.");
    }
}
