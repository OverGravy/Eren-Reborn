// Cache degli ultimi messaggi (ricevuti e inviati) per poterli citare.
// Per citare un messaggio Baileys vuole l'oggetto completo, non solo il suo id: il backend ci manda l'id e il bridge ritrova il messaggio qui.
// Sta solo in memoria (mai su disco e mai nei log) e si svuota a ogni riavvio: una citazione molto vecchia, semplicemente, non si fa.

//quanti  messaggi tenere: i più vecchi escono per primi 
const MAX_MESSAGES = 1000;

// mappa con chiave "chat|id" -> messaggio completo. La map ricorda l'ordine di inserimento. il primo elemento è il più vecchio
const cache = new Map();

function keyOf(chatId, messageId){
    return `${chatId}|${messageId}`;
}


// Salva un messaggio nella forma di bailes: ha una Key.remoteJid e Key.id. Se manca uno dei due noin fa nulla
export function rememberMessage(msg){
    const chatId = msg?.key?.remoteJid;
    const messageId = msg?.key?.id;

    if(!chatId || !messageId) return; // senza i due è un problema

    cache.set(keyOf(chatId, messageId), msg); // aggiunge alla cache il messaggio 
    if (cache.size > MAX_MESSAGES) {
        cache.delete(cache.keys().next().value); // toglie il più vecchio
    }
}

// restituisce il messaggio completo, o null se non è (più) in cache.
// La chiave comprende la chat: lo stesso id in un'altra chat non si trova, quindi una citazione non esce mai dalla sua chat
export function findMessage(chatId, messageId) {
    return cache.get(keyOf(chatId, messageId)) ?? null;
}