// Quali chat WhatsApp gestisce il bridge, riconosciute dal suffisso dell'ID:
// - gruppi: finiscono con @g.us
// - contatti privati: finiscono con @s.whatsapp.net (o @lid, l'ID anonimo che WhatsApp sta introducendo)
// Restano fuori lo stato (status@broadcast), le liste broadcast, i canali e simili.

// vero se l'ID è quello di un gruppo
export function isGroupChat(chatId) {
    return typeof chatId === "string" && chatId.endsWith("@g.us");
}

// vero se l'ID è quello di un gruppo o di un contatto privato
export function isSupportedChat(chatId) {
    return (
        isGroupChat(chatId) ||
        (typeof chatId === "string" && (chatId.endsWith("@s.whatsapp.net") || chatId.endsWith("@lid")))
    );
}
