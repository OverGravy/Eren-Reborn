// Server HTTP locale del bridge: espone POST /send e GET /health (contratto in docs/API.md).
// Ascolta SOLO su 127.0.0.1: non è raggiungibile da altri computer.
// Non contiene la logica del bot: invia soltanto ciò che il backend chiede.

import http from "node:http";
import { isSupportedChat } from "./chats.js";
import { logger } from "./logger.js";
import { getSock, isConnected } from "./whatsapp.js";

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
async function handleSend(req, res) {
    let body;

    try {
        body = await readJsonBody(req); // arriva body e lo leggo dallo stram
    } catch (error) {
        logger.warn(`/send: richiesta non valida (${error.message})`);
        return sendJson(res, 400, { ok: false, error: "Corpo della richiesta non valido" });
    }

    // controllo i due campi previsti da API.md
    const { chat_id: chatId, text } = body ?? {};

    // il chat_id deve essere quello di un gruppo o di un contatto privato
    if (!isSupportedChat(chatId)) {
        return sendJson(res, 400, { ok: false, error: "chat_id mancante o non valido" });
    }

    // se manca il text ritorno un errore
    if (typeof text !== "string" || text.trim() === "") {
        return sendJson(res, 400, { ok: false, error: "text mancante o vuoto" });
    }

    // senza connessione a WA non si può inviare
    const sock = getSock(); // otengo il socket per sparare il messaggio 
    if (!sock || !isConnected()) {
        logger.warn("/send: WhatsApp non connesso");
        return sendJson(res, 503, { ok: false, error: "WhatsApp non connesso" });
    }

    // try dell'invio sul socket per WA del messaggio 
    try {
        await sock.sendMessage(chatId, { text });

        // nel log non scrivoil messaggio
        logger.info(`Messaggio inviato su richiesta del backend: chat=${chatId} lunghezza=${text.length}`);
        return sendJson(res, 200, { ok: true });
    } catch (error) {
        logger.error(`/send: invio fallito: ${error.message}`);
        return sendJson(res, 500, { ok: false, error: "Invio non riuscito" });
    }

}

// function che gestisce le richieste variae smistandole per path
async function handleRequest(req, res) {
    const { pathname } = new URL(req.url, `http://${HOST}`);

    // handle della richiesta su health
    if (pathname === "/health") {
        if (req.method !== "GET") return sendJson(res, 405, { error: "Metodo non consentito" });
        return sendJson(res, 200, { status: "ok", whatsapp_connected: isConnected() }); // risposta se la situa  
    }

    // handle di send
    if (pathname === "/send") {
        if (req.method !== "POST") return sendJson(res, 405, { error: "Metodo non consentito" });
        return handleSend(req, res);
    }

    return sendJson(res, 404, { error: "Percorso non trovato" });
}


// avvia il server su 127.0.0.1 e sulla porta BRIDGE PORT, di default 3001
export function startServer() {
    const port = Number(process.env.BRIDGE_PORT) || 3001;

    const server = http.createServer((req, res) => {
        handleRequest(req, res).catch((error) => {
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