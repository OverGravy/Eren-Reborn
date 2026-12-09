// Gestione dei messaggi in arrivo da WhatsApp: controlla che siano messaggi di gruppo o di un contatto
// privato, con del testo, e prepara i dati da inoltrare al backend.
// Non contiene la logica del bot: quella sta tutta nel backend.

import { forwardToBackend } from "./backend.js"; // invio dei messaggi al backend
import { isGroupChat, isSupportedChat } from "./chats.js"; // quali chat gestire (gruppi e contatti)
import { logger } from "./logger.js"; // log su console e su file
import { rememberMessage } from "./messageCache.js"; // messaggi da poter citare

// funzione che estrae il testo da un messaggio Baileys (ritorna null se non è un messaggio di testo)
function extractText(message) {
    return message?.conversation ?? message?.extendedTextMessage?.text ?? null;
}

// funzione che estrae l'ID del messaggio a cui si sta rispondendo (null se non è una risposta).
// Il testo del messaggio citato NON si inoltra: il backend lo ritrova da solo, se l'ha salvato, con questo ID
function extractReplyToId(message) {
    return message?.extendedTextMessage?.contextInfo?.stanzaId ?? null;
}

// controlla che sia un messaggio da elaborare (gruppo o contatto) e prepara i dati per il backend
// restituisce null se il messaggio va ignorato
function buildIncomingPayload(msg) {
    const chatId = msg.key.remoteJid;

    // non riprendo i messaggi scritti da me stesso
    if (msg.key.fromMe) return null;

    // gruppi e contatti privati sì; stati, liste broadcast e canali no
    if (!isSupportedChat(chatId)) return null;

    // in un gruppo chi scrive è "participant"; in una chat privata è il contatto stesso (remoteJid)
    const senderId = isGroupChat(chatId) ? msg.key.participant : chatId;
    if (!senderId) return null;

    // PER ORA ignora foto, sticker, eventi del sistema e tutto ciò che non è testo
    const text = extractText(msg.message);
    if (!text) return null; // TODO: gestire documenti e altri tipi di messaggio

    // il timestamp può essere un numero o un oggetto Long: lo converto in numero
    const ts = msg.messageTimestamp;

    // struttura prevista da docs/API.md (POST /incoming)
    return {
        chat_id: chatId,
        message_id: msg.key.id,
        sender_id: senderId,
        sender_name: msg.pushName ?? "",
        text,
        file_path: null,
        reply_to_message_id: extractReplyToId(msg.message),
        timestamp: Number(ts?.toNumber?.() ?? ts) || Math.floor(Date.now() / 1000),
    };
}

// gestisce l'evento "messages.upsert": nuovi messaggi in arrivo
export async function handleMessagesUpsert(sock, { messages, type }) {
    // "notify" = c'è un nuovo messaggio; gli altri tipi sono messaggi vecchi dello storico
    if (type !== "notify") return;

    for (const msg of messages) {
        const payload = buildIncomingPayload(msg);
        if (!payload) continue;
        
        // salco il messaggio in cache il backend potrebbe chiedere di citarlo (POST /send con reply_to_message_id)
        rememberMessage(msg);

        // nel log NON scrivo il testo del messaggio (privacy): solo chat, id e lunghezza
        logger.info(`Messaggio ricevuto: chat=${payload.chat_id} id=${payload.message_id} lunghezza=${payload.text.length}`);

        // inoltra il messaggio al backend e, se risponde, invia la risposta nella chat
        const reply = await forwardToBackend(payload);
        if (reply) {
            try {
                await sock.sendMessage(payload.chat_id, { text: reply });
                logger.info(`Risposta inviata: chat=${payload.chat_id} lunghezza=${reply.length}`);
            } catch (error) {
                // WhatsApp non connesso o chat non valida: logga e passa al messaggio successivo
                logger.error(`Invio della risposta fallito: ${error.message}`);
            }
        }
    }
}
