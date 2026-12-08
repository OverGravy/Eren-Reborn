// Test di connessione del bridge: avvia index.js come processo figlio, mostra l'output
// nel terminale (compreso il QR da scansionare) e lo salva in Tests/logs/ con data e ora.
// Nel file di log il QR NON viene salvato (è un dato sensibile): resta solo l'evento "QR mostrato".
//
// Uso (da bridge/):  node Tests/test_connection.js
// Esito: la prova riesce se compare "Connesso a WhatsApp"; poi il bridge viene fermato.

import { spawn } from "node:child_process";
import { mkdirSync, createWriteStream, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { createInterface } from "node:readline";

const BRIDGE_DIR = join(dirname(fileURLToPath(import.meta.url)), "..");
const LOGS_DIR = join(BRIDGE_DIR, "Tests", "logs");
const TIMEOUT_MS = 3 * 60 * 1000; // tempo massimo per scansionare il QR e connettersi
const AFTER_OPEN_MS = 10 * 1000; // dopo la connessione aspetta un po' e poi ferma il bridge

mkdirSync(LOGS_DIR, { recursive: true });

const now = new Date();
const stamp = now.toISOString().replace(/[:T]/g, "-").slice(0, 19);
const logPath = join(LOGS_DIR, `connection_${stamp}.log`);
const log = createWriteStream(logPath);

// scrive una riga nel log con l'orario
function write(text) {
    log.write(`[${new Date().toISOString()}] ${text}\n`);
}

// legge la versione di Baileys installata
function baileysVersion() {
    try {
        const pkg = JSON.parse(readFileSync(join(BRIDGE_DIR, "node_modules", "baileys", "package.json"), "utf8"));
        return pkg.version;
    } catch {
        return "sconosciuta";
    }
}

write("=== TEST CONNESSIONE BRIDGE ===");
write(`Node: ${process.version} | Baileys: ${baileysVersion()} | Sistema: ${process.platform}`);
write(`Timeout massimo: ${TIMEOUT_MS / 1000}s`);

const summary = { qrShown: 0, closed: [], opened: false, loggedOut: false, errors: 0 };
const startedAt = Date.now();

// il bridge figlio scrive il suo log di esecuzione con quelli dei test (Tests/logs/bridge/), non in logs/bridge/
// (dotenv non sovrascrive le variabili già presenti, quindi vince questa)
const child = spawn(process.execPath, ["index.js"], {
    cwd: BRIDGE_DIR,
    env: { ...process.env, LOG_DIR: join(LOGS_DIR, "bridge") },
});

// elabora ogni riga di output del bridge
function handleLine(line, stream) {
    // le righe del disegno del QR (caratteri a blocchi) si mostrano ma non si salvano
    if (/[█▀▄]/.test(line)) {
        console.log(line);
        return;
    }
    console.log(line);
    write(`${stream}: ${line}`);

    if (line.includes("QR pronto")) summary.qrShown++;
    const closed = line.match(/(?:Connessione chiusa|Abbinamento completato) \(codice (\w+)\)/);
    if (closed) summary.closed.push(closed[1]);
    if (line.includes("Sessione chiusa da WhatsApp")) summary.loggedOut = true;
    if (stream === "stderr") summary.errors++;
    if (line.includes("Connesso a WhatsApp") && !summary.opened) {
        summary.opened = true;
        write(`Connessione riuscita dopo ${Math.round((Date.now() - startedAt) / 1000)}s: fermo il bridge tra ${AFTER_OPEN_MS / 1000}s`);
        setTimeout(() => child.kill(), AFTER_OPEN_MS);
    }
}

createInterface({ input: child.stdout }).on("line", (l) => handleLine(l, "stdout"));
createInterface({ input: child.stderr }).on("line", (l) => handleLine(l, "stderr"));

const timer = setTimeout(() => {
    write("Timeout raggiunto: fermo il bridge");
    child.kill();
}, TIMEOUT_MS);

child.on("exit", (code, signal) => {
    clearTimeout(timer);
    const seconds = Math.round((Date.now() - startedAt) / 1000);
    const result = summary.opened ? "RIUSCITO" : summary.loggedOut ? "FALLITO (logout)" : "FALLITO (mai connesso)";
    write("--- RIEPILOGO ---");
    write(`Esito: ${result}`);
    write(`QR mostrati: ${summary.qrShown} | Connessione aperta: ${summary.opened}`);
    write(`Codici di chiusura: ${summary.closed.join(", ") || "nessuno"} | Righe su stderr: ${summary.errors}`);
    write(`Durata: ${seconds}s | Uscita processo: codice ${code}, segnale ${signal}`);
    log.end(() => {
        console.log(`\nEsito: ${result}. Log salvato in: ${logPath}`);
        process.exit(summary.opened ? 0 : 1);
    });
});
