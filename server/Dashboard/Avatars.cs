// Le foto profilo delle chat per la dashboard: le chiede al bridge (che le ha da WhatsApp), le tiene in data/avatars/ (fuori da git) e le rinfresca
// ogni 7 giorni. Se la foto non c'è (privacy, nessuna foto, bridge spento) la dashboard mostra le iniziali: questo servizio restituisce null.
// Il backend non esce mai da 127.0.0.1: la foto la scarica il bridge e arriva qui già in byte.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Eren.Server;

public sealed class AvatarService(BridgeClient bridge, IOptions<DatabaseSettings> database, ILogger<AvatarService> logger, TimeProvider clock)
{
    public static readonly TimeSpan PictureLife = TimeSpan.FromDays(7);  // quanto vale una foto trovata
    public static readonly TimeSpan MissingLife = TimeSpan.FromDays(1);  // quanto vale «questa chat non ha foto»
    private static readonly TimeSpan BridgeDownBackoff = TimeSpan.FromMinutes(1); // se il bridge non risponde non si insiste a ogni pagina

    private readonly string _folder = Path.Combine(Path.GetDirectoryName(database.Value.FullPath)!, "avatars");
    private readonly SemaphoreSlim _bridgeCalls = new(2, 2); // al massimo due richieste insieme al bridge: una tabella con 20 chat non lo travolge
    private readonly Dictionary<string, DateTimeOffset> _bridgeDownUntil = [];
    private readonly object _lock = new();

    // Il nome del file è un hash dell'id della chat: nessun id (nemmeno uno strano) può uscire dalla cartella o sovrascrivere altro
    private string PictureFile(string chatId) => Path.Combine(_folder, Hash(chatId) + ".jpg");
    private string MissingFile(string chatId) => Path.Combine(_folder, Hash(chatId) + ".none");
    private static string Hash(string chatId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chatId)))[..32].ToLowerInvariant();

    private bool IsFresh(string file, TimeSpan life) => File.Exists(file) && clock.GetUtcNow() - File.GetLastWriteTimeUtc(file) < life;

    /// <summary>La foto della chat (JPEG), oppure null se non c'è. Usa quella in cache se è recente, altrimenti la chiede al bridge.</summary>
    public async Task<byte[]?> GetPictureAsync(string chatId, CancellationToken cancellation = default)
    {
        if (IsFresh(PictureFile(chatId), PictureLife))
            return await File.ReadAllBytesAsync(PictureFile(chatId), cancellation);
        if (IsFresh(MissingFile(chatId), MissingLife))
            return null;

        // da rinfrescare. Se il bridge è irraggiungibile (o WhatsApp non connesso) si tiene quella vecchia, se c'è, senza insistere per un minuto
        if (BridgeIsDown(chatId))
            return await ReadStaleAsync(chatId, cancellation);

        await _bridgeCalls.WaitAsync(cancellation);
        ChatInfo? info;
        try
        {
            info = await bridge.GetChatInfoAsync(chatId, cancellation);
        }
        finally
        {
            _bridgeCalls.Release();
        }

        if (info is null)
        {
            lock (_lock)
                _bridgeDownUntil[chatId] = clock.GetUtcNow() + BridgeDownBackoff;
            return await ReadStaleAsync(chatId, cancellation);
        }
        return await StoreAsync(chatId, info.Picture, cancellation);
    }

    /// <summary>
    /// Nome (se è un gruppo) e foto di una chat, chiesti SEMPRE al bridge: per precompilare «Aggiungi chat». La foto si salva in cache.
    /// Restituisce null se il bridge non risponde.
    /// </summary>
    public async Task<ChatInfo?> GetInfoAsync(string chatId, CancellationToken cancellation = default)
    {
        await _bridgeCalls.WaitAsync(cancellation);
        ChatInfo? info;
        try
        {
            info = await bridge.GetChatInfoAsync(chatId, cancellation);
        }
        finally
        {
            _bridgeCalls.Release();
        }
        if (info is not null)
            await StoreAsync(chatId, info.Picture, cancellation);
        return info;
    }

    /// <summary>Toglie dalla cache la foto di una chat (quando la chat si rimuove).</summary>
    public void Forget(string chatId)
    {
        foreach (var file in new[] { PictureFile(chatId), MissingFile(chatId) })
            if (File.Exists(file))
                File.Delete(file);
    }

    private async Task<byte[]?> StoreAsync(string chatId, byte[]? picture, CancellationToken cancellation)
    {
        Directory.CreateDirectory(_folder);
        if (picture is null)
        {
            // niente foto (o l'ha tolta): si ricorda per un giorno e si cancella quella vecchia
            if (File.Exists(PictureFile(chatId)))
                File.Delete(PictureFile(chatId));
            await File.WriteAllBytesAsync(MissingFile(chatId), [], cancellation);
            File.SetLastWriteTimeUtc(MissingFile(chatId), clock.GetUtcNow().UtcDateTime);
            return null;
        }

        await File.WriteAllBytesAsync(PictureFile(chatId), picture, cancellation);
        File.SetLastWriteTimeUtc(PictureFile(chatId), clock.GetUtcNow().UtcDateTime);
        if (File.Exists(MissingFile(chatId)))
            File.Delete(MissingFile(chatId));
        logger.LogInformation("Foto profilo aggiornata: chat={ChatId} byte={Length}", chatId, picture.Length);
        return picture;
    }

    private bool BridgeIsDown(string chatId)
    {
        lock (_lock)
            return _bridgeDownUntil.TryGetValue(chatId, out var until) && clock.GetUtcNow() < until;
    }

    private async Task<byte[]?> ReadStaleAsync(string chatId, CancellationToken cancellation) =>
        File.Exists(PictureFile(chatId)) ? await File.ReadAllBytesAsync(PictureFile(chatId), cancellation) : null;
}
