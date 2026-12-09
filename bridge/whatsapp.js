// Connessione a WhatsApp con Baileys: QR, riconnessione e socket corrente.
// Non contiene logica del bot: i messaggi in arrivo vengono passati a una funzione
// ricevuta da fuori (onMessages), così questo file resta indipendente da messages.js.

import makeWASocket, { useMultiFileAuthState, DisconnectReason } from "baileys";
import qrcode from "qrcode-terminal"; // serve a disegnare il QR nel terminale
import { logger, baileysLogger } from "./logger.js"; // log su console e su file

// attesa prima di ritentare la connessione
const RECONNECT_DELAY_MS = 3000;

// cartella della sessione: se non è nel .env usa "./auth_info"
const AUTH_DIR = process.env.AUTH_DIR ?? "./auth_info";

// socket attuale: viene ricreato a ogni riconnessione, per questo lo tengo qui
let currentSock = null;
let connected = false;
let connectionState = "starting"; // ultimo stato comunicato da baileys: starting, connecting, open, close

// stato della sessione, per GET /health
export function getConnectionState() {
    return connectionState;
}

// restituisce il socket attuale (null se non ancora creato)
export function getSock() {
    return currentSock;
}

// dice se WhatsApp è collegato in questo momento
export function isConnected() {
    return connected;
}

// mostra il QR nel terminale
function showQr(qr) {
    // il QR si disegna solo in console: non va mai scritto nel file di log
    logger.info("QR pronto: scansionalo da WhatsApp > Dispositivi collegati");
    qrcode.generate(qr, { small: true });
}

// gestisce gli eventi di connessione
// onMessages serve per ricreare il socket con gli stessi handler in caso di riconnessione
function handleConnectionUpdate(update, onMessages) {
    // estrae le informazioni di update della connessione
    const { connection, lastDisconnect, qr } = update;

    if (connection) {
        connectionState = connection; // "connecting", "open" o "close"
    }

    if (qr) {
        showQr(qr);
    }

    // connessione aperta
    if (connection === "open") {
        connected = true;
        logger.info("Connesso a WhatsApp");
    }

    // connessione chiusa: decide se e come riconnettersi
    if (connection === "close") {
        connected = false;
        const statusCode = lastDisconnect?.error?.output?.statusCode;
        const loggedOut = statusCode === DisconnectReason.loggedOut;
        // serve a capire se il restart è veramente necessario
        const restartRequired = statusCode === DisconnectReason.restartRequired;

        if (loggedOut) {
            logger.error("Sessione chiusa da WhatsApp. Ferma il bridge, cancella la cartella 'auth_info' e riavvia per avere un nuovo QR.");
            process.exit(1); // TODO, trovare un modo meno drastico
        } else if (restartRequired) {
            // abbinamento completato: WhatsApp chiede di riaprire la connessione
            logger.info(`Abbinamento completato (codice ${statusCode}): riapro la connessione...`);
            startWhatsApp(onMessages).catch((error) => logger.error(error, "Riapertura della connessione fallita"));
        } else {
            logger.warn(`Connessione chiusa (codice ${statusCode}). Riconnessione tra 3 secondi...`);
            setTimeout(
                () => startWhatsApp(onMessages).catch((error) => logger.error(error, "Riconnessione fallita")),
                RECONNECT_DELAY_MS,
            );
        }
    }
}

// avvia la connessione a WhatsApp; onMessages(sock, evento) viene chiamata per ogni "messages.upsert"
export async function startWhatsApp(onMessages) {
    // legge la sessione dalla cartella (o ne crea una nuova); await aspetta che finisca prima di continuare
    const { state, saveCreds } = await useMultiFileAuthState(AUTH_DIR);

    // crea il socket con Baileys usando le credenziali della sessione
    const sock = makeWASocket({ auth: state, logger: baileysLogger });
    currentSock = sock;

    // ogni volta che le credenziali cambiano le salva
    sock.ev.on("creds.update", saveCreds);

    sock.ev.on("connection.update", (update) => handleConnectionUpdate(update, onMessages));

    // gestione messaggi in ingresso
    sock.ev.on("messages.upsert", (event) => onMessages(sock, event));
}
