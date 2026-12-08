// Bridge WhatsApp: punto di avvio che collega le varie parti.
// Non contiene logica del bot: quella sta tutta nel backend.

import "dotenv/config"; // serve per leggere il file .env (deve restare il primo import)
import { logger, logFilePath } from "./logger.js"; // log su console e su file
import { startWhatsApp } from "./whatsapp.js"; // connessione a WhatsApp
import { handleMessagesUpsert } from "./messages.js"; // gestione dei messaggi in arrivo
import { startServer } from "./server.js"; // server locale con POST /send e GET /health (usato per i promemoria)

logger.info(`Bridge avviato (Node ${process.version}). File di log: ${logFilePath}`);

// errori non gestiti: li scrivo nel log prima che il processo si fermi
process.on("uncaughtException", (error) => {
    logger.fatal(error, "Errore non gestito");
    process.exit(1);
});
process.on("unhandledRejection", (error) => {
    logger.error(error, "Promise rifiutata e non gestita");
});

// il server HTTP parte subito (ascolta solo su 127.0.0.1): senza WhatsApp connesso /send risponde 503
startServer();

startWhatsApp(handleMessagesUpsert).catch((error) => logger.fatal(error, "Avvio del bridge fallito"));
