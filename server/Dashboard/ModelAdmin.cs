// Il cambio del modello dalla dashboard. LM Studio scarica e ricarica il modello (può durare decine di secondi) e nel frattempo Eren non risponde:
// per questo si cambia solo a coda vuota e con il semaforo dei lavori preso, così nessuna risposta parte a metà. Se il caricamento fallisce
// si torna al modello di prima.

using System.Threading.Channels;

namespace Eren.Server;

public sealed class ModelAdmin(LmStudio lmStudio, ModelSelection selection, SettingsStore settings, WorkGate gate, Channel<ReplyJob> queue, ILogger<ModelAdmin> logger)
{
    /// <summary>Il modello in uso adesso.</summary>
    public string Current => selection.Name;

    /// <summary>Si può cambiare adesso? No se c'è una risposta in corso o dei messaggi in coda (niente da interrompere).</summary>
    public bool IsIdle => !gate.IsBusy && queue.Reader.Count == 0;

    public Task<LmStatus> StatusAsync(CancellationToken cancellation = default) => lmStudio.GetStatusAsync(cancellation);

    public Task<IReadOnlyList<LmModel>> ListDownloadedAsync(CancellationToken cancellation = default) => lmStudio.ListDownloadedAsync(cancellation);

    /// <summary>Cambia il modello: lo carica in LM Studio e, solo se è andata bene, lo ricorda (resta anche dopo un riavvio).</summary>
    public async Task<AdminResult> ChangeAsync(string model, CancellationToken cancellation = default)
    {
        model = (model ?? "").Trim();
        if (model.Length == 0 || model.Length > 200 || model.Any(char.IsControl))
            return AdminResult.Fail("Scegli un modello dall'elenco.");
        if (model == selection.Name)
            return AdminResult.Fail("Questo modello è già quello in uso.");
        if (!IsIdle)
            return AdminResult.Fail("Eren sta rispondendo o ha messaggi in coda: riprova tra un momento.");

        using var turn = await gate.EnterAsync(cancellation); // da qui i lavori aspettano
        var previous = selection.Name;
        selection.Set(model);
        try
        {
            lmStudio.ForgetStatus();
            await lmStudio.EnsureReadyAsync(cancellation);
            await settings.SetAsync(SettingKeys.Model, model, cancellation);
            logger.LogInformation("Modello cambiato dalla dashboard: {Previous} -> {Model}", previous, model);
            return AdminResult.Success($"Modello caricato: {model}.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // non è riuscito: si torna al modello di prima (e si prova a ricaricarlo)
            logger.LogWarning("Cambio del modello non riuscito ({ErrorType}: {Message}): torno a {Previous}", error.GetType().Name, error.Message, previous);
            selection.Set(previous);
            lmStudio.ForgetStatus();
            try { await lmStudio.EnsureReadyAsync(CancellationToken.None); }
            catch (Exception restoreError) { logger.LogWarning("Anche il ripristino non è riuscito: {ErrorType}", restoreError.GetType().Name); }
            return AdminResult.Fail($"Non sono riuscito a caricare «{model}»: {error.Message}. Resta {previous}.");
        }
    }
}
