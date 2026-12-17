// La mappa del menu: le pagine della dashboard, i loro titoli e le icone. La usano sia il menu laterale sia il titolo in alto, così non si scrivono due volte.

namespace Eren.Server.Dashboard;

public sealed record Section(string Path, string Title, string Icon);

public sealed record SectionGroup(string Key, string Title, string Icon, IReadOnlyList<Section> Items);

public static class Sections
{
    public static readonly Section Home = new("", "Home", "home");
    public static readonly Section Chats = new("chats", "Chat", "chat");
    public static readonly Section Reminders = new("reminders", "Promemoria", "bell");
    public static readonly Section About = new("about", "About", "info");

    public static readonly SectionGroup Console = new("console", "Console", "terminal",
    [
        new("console/backend", "Backend", "cpu"),
        new("console/bridge", "Bridge", "plug"),
    ]);

    public static readonly SectionGroup Settings = new("settings", "Impostazioni", "sliders",
    [
        new("settings/general", "Generali", "sliders"),
        new("settings/model", "Modello", "box"),
        new("settings/instructions", "Istruzioni", "book"),
        new("settings/look", "Aspetto", "palette"),
    ]);

    public static IEnumerable<SectionGroup> Groups => [Console, Settings];

    /// <summary>Il gruppo a cui appartiene un percorso («console/backend» è nel gruppo Console), o null.</summary>
    public static SectionGroup? GroupOf(string path) => Groups.FirstOrDefault(g => g.Items.Any(item => item.Path == path));

    /// <summary>Il titolo della pagina per il percorso (senza query).</summary>
    public static string TitleOf(string path)
    {
        path = path.Split('?', '#')[0].Trim('/');
        var all = new[] { Home, Chats, Reminders, About }.Concat(Groups.SelectMany(g => g.Items));
        return all.FirstOrDefault(section => section.Path == path)?.Title ?? "Dashboard";
    }
}
