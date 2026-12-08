// Il contratto con il bridge: i record di POST /incoming e il riconoscimento dei chat_id.
// Il client per POST /send e GET /health arriva nella fase 3 della roadmap (docs/ROADMAP_V2.md).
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