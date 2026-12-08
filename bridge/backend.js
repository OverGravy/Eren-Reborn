// Comunicazione con il backend: invia i messaggi a POST /incoming
// e restituisce il testo della risposta (contratto in docs/API.md)
// Non contiene la logica del bot: quella sta tutta nel backend.

import { logger } from "./logger.js"; // log su console e su file

// tempo massimo di attesa della risposta dal modello
const DEFAULT_TIMEOUT_MS = 120000;

export async function forwardToBackend(payload) {

    const backendUrl = process.env.BACKEND_URL ?? "http://127.0.0.1:8001";    const timeoutMs = Number(process.env.BACKEND_TIMEOUT_MS) || DEFAULT_TIMEOUT_MS;

    // uso il try catch per inviare una richiesta al backend in POST per inviare dei dati, il payload
    try {
        const response = await fetch(`${backendUrl}/incoming`, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(payload),
            signal: AbortSignal.timeout(timeoutMs),
        });


        // errore nel backend: il bridge resta in silenzio nella chat e scrive solo nel log
        if (!response.ok) {
            logger.warn(`Backend: errore HTTP ${response.status} su /incoming`);
            return null;
        }

        const data = await response.json();

        // risponde nella chat solo se reply è un testo non vuoto
        if (typeof data.reply === "string" && data.reply.trim() !== "") {
            return data.reply;
        }
        logger.debug("Backend: nessuna risposta da inviare");
        return null;
    } catch (error) {
        // backend spento, risposta troppo lenta o JSON non valido
        logger.warn(`Backend non raggiungibile o troppo lento: ${error.message}`);
        return null;
    }
}