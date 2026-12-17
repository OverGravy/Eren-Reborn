// Il contratto con il bridge: i record di POST /incoming, il riconoscimento dei chat_id e il client per POST /send (docs/API.md).

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eren.Server;

/// <summary>Un messaggio inoltrato dal bridge (POST /incoming). Nel JSON i nomi sono in snake_case (chat_id...).</summary>
public sealed record IncomingMessage(
   string ChatId, string MessageId, string SenderId, string SenderName,
   string Text, string? FilePath, string? ReplyToMessageId, long Timestamp);

/// <summary>La risposta a POST /incoming: il testo da inviare, oppure null se il bot non risponde.</summary>
public sealed record BotReply(string? Reply = null);

/// <summary>Riconosce il tipo di chat dal suffisso dell'id: un id con un suffisso diverso non è valido.</summary>
public static class ChatIds
{
    /// <returns> "group", "private" oppure null se il chat_id non è valido. </returns>
    public static string? Kind(string? chatId)
    {
        if (string.IsNullOrEmpty(chatId))
            return null;
        if (HasSuffix(chatId, "@g.us"))
            return "group";
        if (HasSuffix(chatId, "@s.whatsapp.net") || HasSuffix(chatId, "@lid"))
            return "private";
        return null;
    }

    private static bool HasSuffix(string chatId, string suffix) =>
        chatId.Length > suffix.Length && chatId.EndsWith(suffix, StringComparison.Ordinal);

}

///<summary> il messaggio inviato: l'id vero di whatsaèè (null se il bridge non l'ha restituito) e se è partito da una citazione 
/// </summary>
public sealed record SentMessage(string? MessageId, bool Quoted);

/// <summary>Cosa dice il bridge di sé (GET /health). Reachable = false se non risponde.</summary>
public sealed record BridgeHealth(bool Reachable, bool WhatsAppConnected, string State);

/// <summary>Nome del gruppo e foto profilo (anteprima JPEG) di una chat, come li dà WhatsApp tramite il bridge. Entrambi possono mancare.</summary>
public sealed record ChatInfo(string? Name, byte[]? Picture);

/// <summary>L'invio al bridge non è riuscito (bridge spento o lento, WhatsApp non connesso, richiesta rifiutata). StatusCode è il codice HTTP, se c'è.</summary>
public sealed class BridgeException(string message, int? statusCode = null, Exception? inner = null) : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
}

/// <summary>Chiama il bridge (POST /send) per inviare un messaggio su WhatsApp. È l'unico punto del backend che scrive verso il bridge.</summary>
public sealed class BridgeClient(HttpClient http, ILogger<BridgeClient> logger)
{
    // nel JSON i nomi sono in snake_case (chat_id...); i campi null non si mandano (reply_to_message_id assente = nessuna citazione)
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record SendRequest(string ChatId, string Text, string? ReplyToMessageId);

    private sealed record SendResponse(bool Ok, string? MessageId, bool Quoted);

    /// <summary>Invia un testo nella chat; replyToMessageId, se c'è, è il messaggio da citare. Errori: BridgeException.</summary>
    public async Task<SentMessage> SendAsync(string chatId, string text, string? replyToMessageId = null, CancellationToken cancellation = default)
    {
        HttpResponseMessage response;

        // mando al bridge quello da mandare a whatsapp
        try
        {
            response = await http.PostAsJsonAsync("/send", new SendRequest(chatId, text, replyToMessageId), Json, cancellation);
        }
        catch (Exception error) when (error is HttpRequestException || (error is OperationCanceledException && !cancellation.IsCancellationRequested)) // tempo scaduto, non annullato da me
        {
            logger.LogWarning("Il bridge non risponde (chat {ChatId}): {ErrorType}", chatId, error.GetType().Name);
            throw new BridgeException("Il bridge non risponde", inner: error);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                // 503 = WhatsApp non connesso; 400 = richiesta rifiutata; 500 = invio fallito. Il testo non va mai nel log
                logger.LogWarning("Il bridge ha rifiutato l'invio (chat {ChatId}): HTTP {Status}", chatId, status);
                throw new BridgeException($"Il bridge ha risposto HTTP {status}", status);
            }

            SendResponse? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<SendResponse>(Json, cancellation);
            }
            catch (JsonException error)
            {
                logger.LogWarning("Risposta del bridge non valida (chat {ChatId})", chatId);
                throw new BridgeException("Risposta del bridge non valida", status, error);
            }

            var sent = new SentMessage(string.IsNullOrEmpty(body?.MessageId) ? null : body.MessageId, body?.Quoted ?? false);
            logger.LogInformation("Messaggio inviato: chat={ChatId} id={MessageId} lunghezza={Length} citato={Quoted}", chatId, sent.MessageId, text.Length, sent.Quoted);
            return sent;
        }
    }

    private sealed record HealthResponse(string? Status, bool WhatsappConnected, string? WhatsappState);

    private sealed record ChatInfoResponse(bool Ok, string? Name, string? Picture);

    /// <summary>Lo stato del bridge (GET /health), per la dashboard. Non lancia mai: se il bridge non risponde, Reachable è false.</summary>
    public async Task<BridgeHealth> GetHealthAsync(CancellationToken cancellation = default)
    {
        try
        {
            using var response = await http.GetAsync("/health", cancellation);
            if (!response.IsSuccessStatusCode)
                return new BridgeHealth(false, false, "errore");
            var body = await response.Content.ReadFromJsonAsync<HealthResponse>(Json, cancellation);
            return new BridgeHealth(true, body?.WhatsappConnected ?? false, body?.WhatsappState ?? "sconosciuto");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or NotSupportedException || (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            return new BridgeHealth(false, false, "spento");
        }
    }

    /// <summary>
    /// Nome del gruppo e foto profilo di una chat (GET /chat-info), per la dashboard. Restituisce null se il bridge non risponde o WhatsApp non è connesso
    /// (chi chiede mostrerà le iniziali): non lancia mai per questo. Una foto nascosta o assente è un ChatInfo con Picture null.
    /// </summary>
    public async Task<ChatInfo?> GetChatInfoAsync(string chatId, CancellationToken cancellation = default)
    {
        try
        {
            using var response = await http.GetAsync("/chat-info?chat_id=" + Uri.EscapeDataString(chatId), cancellation);
            if (!response.IsSuccessStatusCode)
                return null;
            var body = await response.Content.ReadFromJsonAsync<ChatInfoResponse>(Json, cancellation);
            if (body is not { Ok: true })
                return null;
            return new ChatInfo(string.IsNullOrWhiteSpace(body.Name) ? null : body.Name, string.IsNullOrEmpty(body.Picture) ? null : Convert.FromBase64String(body.Picture));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or FormatException or NotSupportedException || (error is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            logger.LogInformation("Informazioni sulla chat non disponibili (chat {ChatId}): {ErrorType}", chatId, error.GetType().Name);
            return null;
        }
    }
}
