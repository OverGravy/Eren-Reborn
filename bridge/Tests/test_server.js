// Test del server HTTP del bridge (server.js) SENZA backend e SENZA WhatsApp.
// Avvia solo il server su una porta di prova e gli manda richieste finte con fetch.
// Poiché WhatsApp non è connesso, l'invio vero non si può provare: si verifica che
// il server risponda 503 (corretto) e che controlli bene i dati ricevuti.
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
const server = startServer();
await new Promise((resolve) => server.once("listening", resolve));
write(`Server di prova in ascolto su ${BASE}`);

const GROUP = "120363025551234567@g.us";

await check("GET /health", { path: "/health", status: 200, field: { name: "whatsapp_connected", value: false } });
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

server.close();

const seconds = ((Date.now() - startedAt) / 1000).toFixed(1);
write(`Esito finale: ${failed === 0 ? "SUPERATO" : "FALLITO"} (${passed} ok, ${failed} errori) in ${seconds}s`);
write(`Log salvato in: ${logPath}`);
log.end(() => process.exit(failed === 0 ? 0 : 1));
