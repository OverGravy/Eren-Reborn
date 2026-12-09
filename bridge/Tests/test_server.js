// Test del server HTTP del bridge (server.js) SENZA backend e SENZA WhatsApp.
// Avvia solo il server su una porta di prova e gli manda richieste finte con fetch.
// Primo server: WhatsApp NON è connesso, quindi /send deve rispondere 503 e controllare bene i dati ricevuti.
// Secondo server: con un WhatsApp FINTO si prova l'invio riuscito (message_id restituito) e le citazioni.
// Il risultato è salvato in Tests/logs/ con data e ora nel nome.
//
// Uso (da bridge/):  node Tests/test_server.js

import { mkdirSync, createWriteStream, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const BRIDGE_DIR = join(dirname(fileURLToPath(import.meta.url)), "..");
const LOGS_DIR = join(BRIDGE_DIR, "Tests", "logs");
const PORT = 3999; // porta di prova, diversa da quella vera (3001)
const BASE = `http://127.0.0.1:${PORT}`;

// il server legge la porta da qui: va impostata PRIMA di importare server.js
process.env.BRIDGE_PORT = String(PORT);
// i log del bridge scritti durante la prova (logger.js) vanno con quelli dei test, mai nei log di esecuzione veri (logs/bridge/)
process.env.LOG_DIR = join(LOGS_DIR, "bridge");

mkdirSync(LOGS_DIR, { recursive: true });
const stamp = new Date().toISOString().replace(/[:T]/g, "-").slice(0, 19);
const logPath = join(LOGS_DIR, `server_${stamp}.log`);
const log = createWriteStream(logPath);

// scrive una riga sia nel terminale sia nel file di log, con l'orario
function write(text) {
    console.log(text);
    log.write(`[${new Date().toISOString()}] ${text}\n`);
}

// legge la versione di Node e di Baileys (solo informativa)
function baileysVersion() {
    try {
        const pkg = JSON.parse(readFileSync(join(BRIDGE_DIR, "node_modules", "baileys", "package.json"), "utf8"));
        return pkg.version;
    } catch {
        return "sconosciuta";
    }
}

write("=== TEST SERVER HTTP DEL BRIDGE ===");
write(`Node: ${process.version} | Baileys: ${baileysVersion()} | Sistema: ${process.platform}`);

const startedAt = Date.now();
let passed = 0;
let failed = 0;

// manda una richiesta e controlla codice HTTP (e opzionalmente un campo del JSON)
async function check(name, { method = "GET", path, body, rawBody, status, field }) {
    try {
        const options = { method, headers: { "Content-Type": "application/json" } };
        if (rawBody !== undefined) options.body = rawBody;
        else if (body !== undefined) options.body = JSON.stringify(body);

        const res = await fetch(BASE + path, options);
        const data = await res.json();

        let ok = res.status === status;
        if (ok && field) ok = data[field.name] === field.value;
        // controllo anche che l'intestazione sia scritta bene
        if (ok && !res.headers.get("content-type")?.includes("application/json")) ok = false;

        write(`${ok ? "OK    " : "ERRORE"} ${name} -> HTTP ${res.status} ${JSON.stringify(data)}`);
        ok ? passed++ : failed++;
    } catch (error) {
        write(`ERRORE ${name} -> eccezione: ${error.message}`);
        failed++;
    }
}

// carico server.js solo ora, dopo aver impostato la porta
const { startServer } = await import("../server.js");
const server = startServer({ port: PORT }); // WhatsApp vero, ma non connesso
await new Promise((resolve) => server.once("listening", resolve));
write(`Server di prova in ascolto su ${BASE}`);

const GROUP = "120363025551234567@g.us";

await check("GET /health", { path: "/health", status: 200, field: { name: "whatsapp_connected", value: false } });
await check("GET /health dice anche lo stato della sessione", { path: "/health", status: 200, field: { name: "whatsapp_state", value: "starting" } });
await check("POST /health non consentito", { method: "POST", path: "/health", status: 405 });
await check("GET /send non consentito", { path: "/send", status: 405 });
await check("Percorso inesistente", { path: "/boh", status: 404 });
await check("/send con JSON rotto", { method: "POST", path: "/send", rawBody: "{non json", status: 400 });
await check("/send senza chat_id", { method: "POST", path: "/send", body: { text: "ciao" }, status: 400 });
await check("/send con chat_id non supportato", { method: "POST", path: "/send", body: { chat_id: "status@broadcast", text: "ciao" }, status: 400 });
await check("/send senza text", { method: "POST", path: "/send", body: { chat_id: GROUP }, status: 400 });
await check("/send con text di soli spazi", { method: "POST", path: "/send", body: { chat_id: GROUP, text: "   " }, status: 400 });
await check("/send con corpo troppo grande", { method: "POST", path: "/send", body: { chat_id: GROUP, text: "a".repeat(200 * 1024) }, status: 400 });
await check("/send valido ma WhatsApp non connesso", { method: "POST", path: "/send", body: { chat_id: GROUP, text: "ciao" }, status: 503 });

// ---------- secondo server, con un WhatsApp finto ----------
const { rememberMessage, findMessage } = await import("../messageCache.js");

const FAKE_PORT = 3997;
const FAKE_BASE = `http://127.0.0.1:${FAKE_PORT}`;
let sendCalls = []; // cosa ha chiesto il bridge al "socket" finto
let nextId = 1;
let sendShouldFail = false;
const fakeSock = {
    async sendMessage(chatId, content, options) {
        if (sendShouldFail) throw new Error("invio finto fallito");
        sendCalls.push({ chatId, text: content.text, options });
        return { key: { remoteJid: chatId, id: `SENT${nextId++}`, fromMe: true }, message: { conversation: content.text } };
    },
};
const fakeServer = startServer({ whatsapp: { getSock: () => fakeSock, isConnected: () => true, getState: () => "open" }, port: FAKE_PORT });
await new Promise((resolve) => fakeServer.once("listening", resolve));

// manda una richiesta al server finto e restituisce {status, data}
async function call(path, body, method = "POST") {
    const res = await fetch(FAKE_BASE + path, { method, headers: { "Content-Type": "application/json" }, body: body === undefined ? undefined : JSON.stringify(body) });
    return { status: res.status, data: await res.json() };
}

// registra un esito
function verify(name, condition, detail = "") {
    write(`${condition ? "OK    " : "ERRORE"} ${name}${condition ? "" : ` -> ${detail}`}`);
    condition ? passed++ : failed++;
}

write(`Server con WhatsApp finto in ascolto su ${FAKE_BASE}`);

let r = await call("/health", undefined, "GET");
verify("/health con WhatsApp connesso dice anche lo stato", r.status === 200 && r.data.whatsapp_connected === true && r.data.whatsapp_state === "open", JSON.stringify(r));

r = await call("/send", { chat_id: GROUP, text: "ciao" });
verify("/send riuscito restituisce il message_id vero", r.status === 200 && r.data.ok === true && r.data.message_id === "SENT1" && r.data.quoted === false, JSON.stringify(r));
verify("/send senza citazione non passa opzioni a Baileys", sendCalls.length === 1 && sendCalls[0].options === undefined, JSON.stringify(sendCalls));

// un messaggio ricevuto che il bridge ha in cache (come fa messages.js)
const incoming = { key: { remoteJid: GROUP, id: "IN1", fromMe: false, participant: "393331234567@s.whatsapp.net" }, message: { conversation: "domanda" } };
rememberMessage(incoming);

sendCalls = [];
r = await call("/send", { chat_id: GROUP, text: "risposta", reply_to_message_id: "IN1" });
verify("/send con reply_to_message_id in cache cita il messaggio", r.status === 200 && r.data.quoted === true && sendCalls[0]?.options?.quoted === incoming, JSON.stringify({ r, sendCalls }));

sendCalls = [];
r = await call("/send", { chat_id: GROUP, text: "ancora", reply_to_message_id: "SENT1" });
verify("anche un messaggio inviato dal bot si può citare", r.status === 200 && r.data.quoted === true && sendCalls[0]?.options?.quoted?.key?.id === "SENT1", JSON.stringify({ r, sendCalls }));

sendCalls = [];
r = await call("/send", { chat_id: GROUP, text: "boh", reply_to_message_id: "NON-ESISTE" });
verify("reply_to_message_id sconosciuto: il messaggio parte lo stesso, senza citazione", r.status === 200 && r.data.quoted === false && sendCalls.length === 1 && sendCalls[0].options === undefined, JSON.stringify({ r, sendCalls }));

sendCalls = [];
r = await call("/send", { chat_id: "999@g.us", text: "altra chat", reply_to_message_id: "IN1" });
verify("la citazione non esce dalla chat: stesso id in un'altra chat = non citato", r.status === 200 && r.data.quoted === false, JSON.stringify(r));

sendCalls = [];
r = await call("/send", { chat_id: GROUP, text: "ok", reply_to_message_id: null });
verify("reply_to_message_id null = nessuna citazione", r.status === 200 && r.data.quoted === false && sendCalls.length === 1, JSON.stringify(r));

sendCalls = [];
r = await call("/send", { chat_id: GROUP, text: "ok", reply_to_message_id: 123 });
verify("reply_to_message_id non testuale = 400 e niente invio", r.status === 400 && sendCalls.length === 0, JSON.stringify({ r, sendCalls }));
r = await call("/send", { chat_id: GROUP, text: "ok", reply_to_message_id: "" });
verify("reply_to_message_id vuoto = 400", r.status === 400, JSON.stringify(r));

sendShouldFail = true;
r = await call("/send", { chat_id: GROUP, text: "ciao" });
verify("invio fallito = 500 senza testo dell'errore", r.status === 500 && r.data.ok === false && !JSON.stringify(r.data).includes("finto"), JSON.stringify(r));
sendShouldFail = false;

// la cache ha un limite (1000): i messaggi più vecchi escono
for (let i = 0; i < 1100; i++) rememberMessage({ key: { remoteJid: GROUP, id: `BULK${i}` } });
verify("la cache dimentica i messaggi più vecchi", findMessage(GROUP, "BULK0") === null && findMessage(GROUP, "BULK1099") !== null);
verify("la cache ignora messaggi senza chiave", (() => { rememberMessage({}); rememberMessage(undefined); rememberMessage({ key: { id: "X" } }); return true; })());

fakeServer.close();
server.close();

const seconds = ((Date.now() - startedAt) / 1000).toFixed(1);
write(`Esito finale: ${failed === 0 ? "SUPERATO" : "FALLITO"} (${passed} ok, ${failed} errori) in ${seconds}s`);
write(`Log salvato in: ${logPath}`);
log.end(() => process.exit(failed === 0 ? 0 : 1));
