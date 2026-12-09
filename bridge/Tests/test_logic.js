// Test della logica del bridge SENZA backend e SENZA WhatsApp.
// - Il backend è finto: un piccolo server HTTP di prova (porta 3998) che risponde come decido io.
// - WhatsApp è finto: un "sock" che invece di inviare davvero registra i messaggi in una lista.
// Prova messages.js (filtri e payload) e backend.js (risposte, errori, timeout) con
// handleMessagesUpsert, cioè la stessa funzione che il bridge usa con i messaggi veri.
// Verifica anche che il testo dei messaggi NON finisca nel log (privacy).
// Il risultato è salvato in Tests/logs/ con data e ora nel nome.
//
// Uso (da bridge/):  node Tests/test_logic.js

import http from "node:http";
import { mkdirSync, createWriteStream, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const BRIDGE_DIR = join(dirname(fileURLToPath(import.meta.url)), "..");
const LOGS_DIR = join(BRIDGE_DIR, "Tests", "logs");
const FAKE_BACKEND_PORT = 3998;

// va impostato PRIMA di importare i moduli del bridge, che leggono queste variabili
process.env.BACKEND_URL = `http://127.0.0.1:${FAKE_BACKEND_PORT}`;
process.env.BACKEND_TIMEOUT_MS = "1000";
// i log del bridge scritti durante la prova (logger.js) vanno con quelli dei test, mai nei log di esecuzione veri (logs/bridge/)
process.env.LOG_DIR = join(LOGS_DIR, "bridge");

mkdirSync(LOGS_DIR, { recursive: true });
const stamp = new Date().toISOString().replace(/[:T]/g, "-").slice(0, 19);
const logPath = join(LOGS_DIR, `logic_${stamp}.log`);
const log = createWriteStream(logPath);

// scrive una riga sia nel terminale sia nel file di log, con l'orario
function write(text) {
    console.log(text);
    log.write(`[${new Date().toISOString()}] ${text}\n`);
}

const startedAt = Date.now();
write("=== TEST LOGICA DEL BRIDGE (senza backend e senza WhatsApp) ===");
write(`Node: ${process.version} | Sistema: ${process.platform}`);

// ---------- backend finto ----------
let received = []; // richieste arrivate al backend finto
let behavior = () => ({ status: 200, body: { reply: null } }); // cosa risponde (cambia a ogni prova)

const fakeBackend = http.createServer(async (req, res) => {
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    received.push({ method: req.method, url: req.url, body: JSON.parse(Buffer.concat(chunks).toString("utf8")) });

    const answer = await behavior();
    if (answer.hang) return; // simula un backend che non risponde mai
    res.writeHead(answer.status, { "Content-Type": "application/json" });
    res.end(JSON.stringify(answer.body));
});
await new Promise((resolve) => fakeBackend.listen(FAKE_BACKEND_PORT, "127.0.0.1", resolve));
write(`Backend finto in ascolto su 127.0.0.1:${FAKE_BACKEND_PORT}`);

// ---------- WhatsApp finto ----------
let sent = []; // messaggi che il bridge ha "inviato"
let sendShouldFail = false;
const fakeSock = {
    async sendMessage(chatId, content) {
        if (sendShouldFail) throw new Error("invio finto fallito");
        sent.push({ chatId, text: content.text });
    },
};

// ---------- messaggi di prova (stessa forma di Baileys) ----------
const GROUP = "120363025551234567@g.us";
const SENDER = "393331234567@s.whatsapp.net";
const SECRET = "TESTO-SEGRETO-DA-NON-LOGGARE";

function makeMsg(overrides = {}) {
    return {
        key: { remoteJid: GROUP, id: "MSG1", fromMe: false, participant: SENDER },
        pushName: "Mario Rossi",
        message: { conversation: "ciao bot" },
        messageTimestamp: 1763110800,
        ...overrides,
    };
}

// ---------- strumenti di verifica ----------
let passed = 0;
let failed = 0;

function check(name, condition, detail = "") {
    write(`${condition ? "OK    " : "ERRORE"} ${name}${condition ? "" : ` -> ${detail}`}`);
    condition ? passed++ : failed++;
}

// azzera lo stato, imposta la risposta del backend, esegue l'upsert e restituisce l'esito
async function run(name, { messages, type = "notify", backend, sendFails = false }, verify) {
    received = [];
    sent = [];
    sendShouldFail = sendFails;
    behavior = backend ?? (() => ({ status: 200, body: { reply: null } }));
    try {
        await handleMessagesUpsert(fakeSock, { messages, type });
        verify();
    } catch (error) {
        check(name, false, `eccezione: ${error.message}`);
    }
}

const { handleMessagesUpsert } = await import("../messages.js");
const { logFilePath } = await import("../logger.js");
const { findMessage } = await import("../messageCache.js");

// ---------- le prove ----------
await run("Messaggio di gruppo con risposta", {
    messages: [makeMsg({ message: { conversation: SECRET } })],
    backend: () => ({ status: 200, body: { reply: "*ciao* a tutti" } }),
}, () => {
    check("Backend chiamato una volta su POST /incoming", received.length === 1 && received[0].method === "POST" && received[0].url === "/incoming", JSON.stringify(received));
    const p = received[0]?.body ?? {};
    check("Payload completo come da API.md",
        p.chat_id === GROUP && p.message_id === "MSG1" && p.sender_id === SENDER &&
        p.sender_name === "Mario Rossi" && p.text === SECRET && p.file_path === null && p.reply_to_message_id === null &&
        p.timestamp === 1763110800,
        JSON.stringify(p));
    check("Risposta inviata nel gruppo giusto", sent.length === 1 && sent[0].chatId === GROUP && sent[0].text === "*ciao* a tutti", JSON.stringify(sent));
});

await run("Backend risponde reply null", { messages: [makeMsg()] }, () => {
    check("reply null: nessun invio", received.length === 1 && sent.length === 0, JSON.stringify(sent));
});

await run("Backend risponde reply vuoto", {
    messages: [makeMsg()],
    backend: () => ({ status: 200, body: { reply: "   " } }),
}, () => {
    check("reply di soli spazi: nessun invio", sent.length === 0, JSON.stringify(sent));
});

await run("Backend risponde errore 500", {
    messages: [makeMsg()],
    backend: () => ({ status: 500, body: { detail: "errore" } }),
}, () => {
    check("errore 500: silenzio nel gruppo", received.length === 1 && sent.length === 0, JSON.stringify(sent));
});

await run("Backend lentissimo (timeout)", {
    messages: [makeMsg()],
    backend: () => ({ hang: true }),
}, () => {
    check("timeout: silenzio nel gruppo e nessun blocco", received.length === 1 && sent.length === 0, JSON.stringify(sent));
});

// backend spento: chiudo il server finto, provo, poi lo riapro
await new Promise((resolve) => fakeBackend.close(resolve));
fakeBackend.closeAllConnections?.();
await run("Backend spento", { messages: [makeMsg()] }, () => {
    check("backend spento: nessun errore e nessun invio", sent.length === 0);
});
await new Promise((resolve) => fakeBackend.listen(FAKE_BACKEND_PORT, "127.0.0.1", resolve));

await run("Chat privata", {
    messages: [makeMsg({ key: { remoteJid: "393331234567@s.whatsapp.net", id: "P1", fromMe: false } })],
}, () => {
    const p = received[0]?.body ?? {};
    check("chat privata inoltrata: chi scrive è il contatto stesso",
        received.length === 1 && p.chat_id === "393331234567@s.whatsapp.net" && p.sender_id === "393331234567@s.whatsapp.net",
        JSON.stringify(p));
});

await run("Chat non supportata (stato)", {
    messages: [makeMsg({ key: { remoteJid: "status@broadcast", id: "S1", fromMe: false } })],
}, () => {
    check("stato ignorato (backend non chiamato)", received.length === 0);
});

await run("Messaggio mio (fromMe)", {
    messages: [makeMsg({ key: { remoteJid: GROUP, id: "M2", fromMe: true } })],
}, () => {
    check("messaggio scritto dal bot ignorato", received.length === 0);
});

await run("Foto senza testo", {
    messages: [makeMsg({ message: { imageMessage: {} } })],
}, () => {
    check("messaggio senza testo ignorato", received.length === 0);
});

await run("Messaggio senza contenuto (evento di sistema)", {
    messages: [makeMsg({ message: undefined })],
}, () => {
    check("evento senza message ignorato senza errori", received.length === 0);
});

await run("Messaggio con risposta/link (extendedTextMessage)", {
    messages: [makeMsg({ message: { extendedTextMessage: { text: "testo esteso" } } })],
}, () => {
    check("testo estratto da extendedTextMessage", received[0]?.body.text === "testo esteso", JSON.stringify(received));
});

await run("Risposta a un altro messaggio (citazione)", {
    messages: [makeMsg({ message: { extendedTextMessage: { text: "sì, va bene", contextInfo: { stanzaId: "MSG-CITATO" } } } })],
}, () => {
    const p = received[0]?.body ?? {};
    check("ID del messaggio citato inoltrato", p.reply_to_message_id === "MSG-CITATO", JSON.stringify(p));
    check("il testo citato NON viene inoltrato", p.text === "sì, va bene" && !JSON.stringify(p).includes("quotedMessage"), JSON.stringify(p));
});

await run("Messaggio esteso senza citazione", {
    messages: [makeMsg({ message: { extendedTextMessage: { text: "link https://esempio.it", contextInfo: {} } } })],
}, () => {
    check("senza citazione reply_to_message_id è null", received[0]?.body.reply_to_message_id === null, JSON.stringify(received[0]?.body));
});

await run("Tipo 'append' (storico)", {
    messages: [makeMsg()],
    type: "append",
}, () => {
    check("messaggi vecchi dello storico ignorati", received.length === 0);
});

await run("Timestamp come oggetto Long", {
    messages: [makeMsg({ messageTimestamp: { toNumber: () => 1763110999 } })],
}, () => {
    check("timestamp Long convertito in numero", received[0]?.body.timestamp === 1763110999, JSON.stringify(received[0]?.body));
});

await run("Timestamp mancante", {
    messages: [makeMsg({ messageTimestamp: undefined })],
}, () => {
    const ts = received[0]?.body.timestamp;
    check("timestamp mancante: usa l'ora attuale", Number.isInteger(ts) && Math.abs(ts - Date.now() / 1000) < 60, String(ts));
});

await run("Pushname mancante", {
    messages: [makeMsg({ pushName: undefined })],
}, () => {
    check("sender_name mancante diventa stringa vuota", received[0]?.body.sender_name === "", JSON.stringify(received[0]?.body));
});

await run("Invio in WhatsApp che fallisce", {
    messages: [makeMsg({ key: { remoteJid: GROUP, id: "A", fromMe: false, participant: SENDER } }),
               makeMsg({ key: { remoteJid: "status@broadcast", id: "X", fromMe: false } }),
               makeMsg({ key: { remoteJid: GROUP, id: "B", fromMe: false, participant: SENDER } })],
    backend: () => ({ status: 200, body: { reply: "ok" } }),
    sendFails: true,
}, () => {
    check("invio fallito: nessun crash e il secondo messaggio è elaborato", received.length === 2, `richieste=${received.length}`);
});

await run("Più messaggi insieme", {
    messages: [makeMsg({ key: { remoteJid: GROUP, id: "A", fromMe: false, participant: SENDER } }),
               makeMsg({ key: { remoteJid: "status@broadcast", id: "X", fromMe: false } }),
               makeMsg({ key: { remoteJid: GROUP, id: "B", fromMe: false, participant: SENDER } })],
    backend: () => ({ status: 200, body: { reply: "risposta" } }),
}, () => {
    const ids = received.map((r) => r.body.message_id).join(",");
    check("elabora in ordine solo quelli di gruppo", ids === "A,B" && sent.length === 2, `ids=${ids} inviati=${sent.length}`);
});

await run("Un messaggio inoltrato finisce in cache e si può citare", {
    messages: [makeMsg({ key: { remoteJid: GROUP, id: "CITA1", fromMe: false, participant: SENDER } })],
}, () => {
    const cached = findMessage(GROUP, "CITA1");
    check("il messaggio ricevuto è in cache con l'oggetto completo", cached?.key?.id === "CITA1" && cached?.message?.conversation === "ciao bot", JSON.stringify(cached));
});

await run("Un messaggio ignorato non finisce in cache", {
    messages: [makeMsg({ key: { remoteJid: "status@broadcast", id: "NOCACHE", fromMe: false } })],
}, () => {
    check("messaggio di una chat non supportata: non in cache", findMessage("status@broadcast", "NOCACHE") === null);
});

// ---------- privacy: il testo dei messaggi non deve essere nel log del bridge ----------
const bridgeLog = readFileSync(logFilePath, "utf8");
check("il testo dei messaggi NON è nel log del bridge", !bridgeLog.includes(SECRET));
check("il log del bridge contiene chat e lunghezza", bridgeLog.includes(`chat=${GROUP}`) && bridgeLog.includes("lunghezza="));

// ---------- fine ----------
await new Promise((resolve) => fakeBackend.close(resolve));
const seconds = ((Date.now() - startedAt) / 1000).toFixed(1);
write(`Esito finale: ${failed === 0 ? "SUPERATO" : "FALLITO"} (${passed} ok, ${failed} errori) in ${seconds}s`);
write(`Log salvato in: ${logPath}`);
log.end(() => process.exit(failed === 0 ? 0 : 1));
