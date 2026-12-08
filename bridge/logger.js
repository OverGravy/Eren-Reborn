// Logger del bridge: scrive le fasi dell'esecuzione sia in console sia in un file di log.
// Ogni avvio del bridge crea un file NUOVO: logs/bridge/bridge_AAAA-MM-GG-HH-mm-ss.log (nella radice del progetto).
// I log dei TEST non stanno qui ma in bridge/Tests/logs/ (i test impostano LOG_DIR per conto loro).
// Nei log non scrivere mai dati sensibili: contenuto dei messaggi, QR, credenziali, auth_info/.

import { mkdirSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import pino from "pino"; // libreria di logging
import pretty from "pino-pretty"; // rende i log leggibili (invece del JSON grezzo)

// cartella dei log di esecuzione: se LOG_DIR non è nel .env usa logs/bridge/ nella radice del progetto
// (calcolata a partire da questo file, così non dipende da dove si lancia il bridge)
const BRIDGE_DIR = path.dirname(fileURLToPath(import.meta.url));
const LOG_DIR = process.env.LOG_DIR ?? path.resolve(BRIDGE_DIR, "..", "logs", "bridge");

// numero con almeno 2 cifre (es. 5 -> "05")
const pad = (n) => String(n).padStart(2, "0");

// data e ora locali per il nome del file, es. 2026-11-15-16-30-00
function timestampForFileName() {
    const d = new Date();
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}-${pad(d.getHours())}-${pad(d.getMinutes())}-${pad(d.getSeconds())}`;
}

// crea la cartella (se manca) e il percorso del file di questa esecuzione
mkdirSync(LOG_DIR, { recursive: true });
export const logFilePath = path.join(LOG_DIR, `bridge_${timestampForFileName()}.log`);

// opzioni comuni: orario locale e niente pid/hostname (rumore inutile)
const baseOptions = {
    translateTime: "SYS:yyyy-mm-dd HH:MM:ss",
    ignore: "pid,hostname",
};

// due destinazioni: console (con colori) e file (senza colori)
const streams = [
    { level: "debug", stream: pretty({ ...baseOptions, colorize: true }) },
    // sync: true scrive subito, così nessuna riga si perde se il bridge si ferma (es. process.exit)
    { level: "debug", stream: pretty({ ...baseOptions, colorize: false, destination: logFilePath, sync: true }) },
];

// livello "debug" sul logger principale: ogni parte poi filtra per conto suo (vedi sotto)
export const logger = pino({ level: "debug" }, pino.multistream(streams));

// logger per Baileys: di default "silent". Per vedere i suoi log metti LOG_LEVEL=warn (o error, info...) nel .env
export const baileysLogger = logger.child({ module: "baileys" }, { level: process.env.LOG_LEVEL ?? "silent" });
