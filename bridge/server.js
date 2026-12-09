// Server HTTP locale del bridge: espone POST /send e GET /health (contratto in docs/API.md).
// Ascolta SOLO su 127.0.0.1: non è raggiungibile da altri computer.
// Non contiene la logica del bot: invia soltanto ciò che il backend chiede.

import http from "node:http";
import { isSupportedChat } from "./chats.js";
import { logger } from "./logger.js";
import { findMessage, rememberMessage } from "./messageCache.js";
import { getConnectionState, getSock, isConnected } from "./whatsapp.js";

// le tre cose che il server chiede a WhatsApp; i test ne passano una versione finta a startServer
const realWhatsApp = { getSock, isConnected, getState: getConnectionState };

// indirizzo su cui ascolta: solo questo computer 
const HOST = "127.0.0.1";

// dimensione massima del corpo di una richiesta (100kb bastano per un testo)
const MAX_BODY_BYTES = 100 * 1024;

//funzione che risponde con un oggetto json e il codice http indicato ad una richiesta 
function sendJson(res, statusCode, data) {
    res.writeHead(statusCode, { "Content-Type": "application/json" }); // passaggio statuscode
    res.end(JSON.stringify(data)); // invia la risposta
}

// funzione che legge il corpo della richiesta e lo trasforma in un oggetto ( da errore se non è un JSON valido o è troppo grande )
async function readJsonBody(req) {
    const chunks = [];
    let size = 0;
    for await (const chunk of req) { // aspetta i chunk che gli invii 
        size += chunk.length;
        if (size > MAX_BODY_BYTES) {
            throw new Error("corpo troppo grande");
        }
        chunks.push(chunk); // aggiungo il pezzo a chunks
    }
    return JSON.parse(Buffer.concat(chunks).toString("utf8"));
}

// funzione che gestisce POST di /send: il back end manda qua il messaggio da inviare 
async function handleSend(req, res, whatsapp) {
    let body;

    try {
        body = await readJsonBody(req); // arriva body e lo leggo dallo stram
    } catch (error) {
        logger.warn(`/send: richiesta non valida (${error.message})`);
        return sendJson(res, 400, { ok: false, error: "Corpo della richiesta non valido" });
    }

    // i campi previsti da docs/API.md: chat_id e text obbligatori, reply_to_message_id facoltativo (il messaggio da citare)
    const { chat_id: chatId, text, reply_to_message_id: replyToId } = body ?? {};

    // il chat_id deve essere quello di un gruppo o di un contatto privato
    if (!isSupportedChat(chatId)) {
        return sendJson(res, 400, { ok: false, error: "chat_id mancante o non valido" });
    }

    // se manca il text ritorno un errore
    if (typeof text !== "string" || text.trim() === "") {
        return sendJson(res, 400, { ok: false, error: "text mancante o vuoto" });
    }

    // se c'è, reply_to_message_id deve essere un testo non vuoto (null o assente = nessuna citazione)
    if (replyToId != null && (typeof replyToId !== "string" || replyToId === "")) {
        return sendJson(res, 400, { ok: false, error: "reply_to_message_id non valido" });
    }

    // senza connessione a WA non si può inviare
    const sock = whatsapp.getSock(); // ottengo il socket per inviare il messaggio
    if (!sock || !whatsapp.isConnected()) {
        logger.warn("/send: WhatsApp non connesso");
        return sendJson(res, 503, { ok: false, error: "WhatsApp non connesso" });
    }

    // try dell'invio sul socket per WA del messaggio 
    try {
        // per citare serve il messaggio completo: si ritrova in cache dall'id. Se non c'è (troppo vecchio, o il bridge è stato riavviato)
        // il messaggio parte lo stesso, senza citazione, e la risposta dice quoted: false
        const quoted = replyToId ? findMessage(chatId, replyToId) : null;
        if (replyToId && !quoted) {
            logger.warn(`/send: messaggio da citare non in cache (chat=${chatId} id=${replyToId}), invio senza citazione`);
        }

        const sent = await sock.sendMessage(chatId, { text }, quoted ? { quoted } : undefined);

        // anche i messaggi inviati si tengono in cache: così si può citare una risposta del bot
        rememberMessage(sent);

        // nel log non scrivo il testo del messaggio
        const messageId = sent?.key?.id ?? null;
        logger.info(`Messaggio inviato su richiesta del backend: chat=${chatId} id=${messageId} lunghezza=${text.length} citato=${Boolean(quoted)}`);
        return sendJson(res, 200, { ok: true, message_id: messageId, quoted: Boolean(quoted) });
    } catch (error) {
        logger.error(`/send: invio fallito: ${error.message}`);
        return sendJson(res, 500, { ok: false, error: "Invio non riuscito" });
    }

}

// function che gestisce le richieste variae smistandole per path
async function handleRequest(req, res, whatsapp) {
    const { pathname } = new URL(req.url, `http://${HOST}`);

    // handle della richiesta su health
    if (pathname === "/health") {
        if (req.method !== "GET") return sendJson(res, 405, { error: "Metodo non consentito" });
        // whatsapp_state: starting (non ancora partito), connecting, open, close
        return sendJson(res, 200, { status: "ok", whatsapp_connected: whatsapp.isConnected(), whatsapp_state: whatsapp.getState() });
    }

    // handle di send
    if (pathname === "/send") {
        if (req.method !== "POST") return sendJson(res, 405, { error: "Metodo non consentito" });
        return handleSend(req, res, whatsapp);
    }

    return sendJson(res, 404, { error: "Percorso non trovato" });
}


// avvia il server su 127.0.0.1 e sulla porta BRIDGE PORT, di default 3001
// (whatsapp e port si passano solo nei test: con un WhatsApp finto si prova anche l'invio riuscito)
export function startServer({ whatsapp = realWhatsApp, port = Number(process.env.BRIDGE_PORT) || 3001 } = {}) {
    const server = http.createServer((req, res) => {
        handleRequest(req, res, whatsapp).catch((error) => {
            logger.error(error, "Errore inatteso nel server HTTP");
            if (!res.headersSent) {
                sendJson(res, 500, { ok: false, error: "Errore interno" });
            }
        })
    });


    // porta già occupata o altro problema all'avvio
    server.on("error", (error) => {
        logger.fatal(error, `Server HTTP non avviato sulla porta ${port}`);
        process.exit(1);
    });

    // il server ascolta 
    server.listen(port, HOST, () => {
        logger.info(`Server HTTP in ascolto su http://${HOST}:${port}`);
    });

    return server;
}