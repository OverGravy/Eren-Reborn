// Il poco JavaScript della dashboard: tutto il resto è C# (Blazor). Serve per quattro cose che il server non può fare da solo:
// applicare tema e palette alla pagina, far scorrere la console in fondo, ricordare se la barra laterale è chiusa, copiare un testo.
window.eren = {
    // applica subito tema e palette (senza ricaricare)
    setLook(theme, palette) {
        document.documentElement.dataset.theme = theme;
        document.documentElement.dataset.palette = palette;
    },

    // porta in fondo un elemento che scorre (la console); true se era già vicino al fondo prima
    isNearBottom(id) {
        const el = document.getElementById(id);
        return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 60;
    },
    scrollToEnd(id) {
        const el = document.getElementById(id);
        if (el) el.scrollTop = el.scrollHeight;
    },

    // la barra laterale chiusa o aperta si ricorda nel browser
    getSidebarCollapsed() {
        try { return localStorage.getItem("eren.sidebar") === "1"; } catch { return false; }
    },
    setSidebarCollapsed(collapsed) {
        try { localStorage.setItem("eren.sidebar", collapsed ? "1" : "0"); } catch { /* browser senza memoria: pazienza */ }
    },

    async copy(text) {
        try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
    },
};
