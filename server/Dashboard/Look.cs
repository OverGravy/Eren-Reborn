// L'aspetto della dashboard: i valori ammessi per tema e palette (qualunque altro valore, anche se arrivasse dal database, torna al predefinito)
// e piccole funzioni per scrivere numeri, date e iniziali nelle pagine.

using System.Globalization;

namespace Eren.Server.Dashboard;

public static class Look
{
    public static readonly string[] Themes = ["auto", "light", "dark"];
    public static readonly string[] Palettes = ["indigo", "teal", "blue", "coral"];

    public static string Theme(string? value) => Themes.Contains(value) ? value! : "auto";
    public static string Palette(string? value) => Palettes.Contains(value) ? value! : "indigo";
}

public static class Fmt
{
    /// <summary>Un numero con il separatore delle migliaia all'italiana: 12.345.</summary>
    public static string Number(long value) => value.ToString("N0", RomeTime.Culture);

    /// <summary>«adesso», «5 min fa», «ieri alle 21:03», «12 dic».</summary>
    public static string Ago(long unixSeconds, DateTimeOffset now)
    {
        var moment = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        var seconds = (now - moment).TotalSeconds;
        if (seconds < 45) return "adesso";
        if (seconds < 3600) return $"{(int)(seconds / 60 + .5)} min fa";
        var local = RomeTime.ToRome(moment);
        var today = RomeTime.ToRome(now).Date;
        if (local.Date == today) return $"oggi alle {local:HH:mm}";
        if (local.Date == today.AddDays(-1)) return $"ieri alle {local:HH:mm}";
        return local.ToString(local.Year == today.Year ? "d MMM" : "d MMM yyyy", RomeTime.Culture);
    }

    /// <summary>«sab 19 dic, 20:30» (ora di Roma).</summary>
    public static string When(long unixSeconds) =>
        RomeTime.ToRome(DateTimeOffset.FromUnixTimeSeconds(unixSeconds)).ToString("ddd d MMM, HH:mm", RomeTime.Culture);

    /// <summary>«3 g 4 h», «2 h 10 min», «45 s».</summary>
    public static string Duration(TimeSpan span)
    {
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays} g {span.Hours} h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours} h {span.Minutes} min";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes} min {span.Seconds} s";
        return $"{(int)span.TotalSeconds} s";
    }

    /// <summary>Millisecondi come «1,8 s» o «320 ms».</summary>
    public static string Millis(double milliseconds) =>
        milliseconds >= 1000 ? (milliseconds / 1000).ToString("0.0", RomeTime.Culture) + " s" : $"{(int)milliseconds} ms";

    /// <summary>Le iniziali per il cerchio senza foto: due lettere dal nome, oppure «#» se la chat non ha un nome.</summary>
    public static string Initials(string? name)
    {
        var words = (name ?? "").Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.FirstOrDefault(char.IsLetterOrDigit)).Where(c => c != default).ToList();
        return words.Count == 0 ? "#" : string.Concat(words.Take(2)).ToUpper(RomeTime.Culture);
    }

    /// <summary>Un colore stabile per chat (dal suo id): ogni chat ha il suo, e resta lo stesso.</summary>
    public static string Hue(string seed)
    {
        var hash = 17;
        foreach (var c in seed)
            hash = unchecked(hash * 31 + c);
        return $"hsl({Math.Abs(hash) % 360} 58% 46%)";
    }

    /// <summary>Un'etichetta per una chat senza nome: la parte iniziale dell'id.</summary>
    public static string ShortId(string chatId)
    {
        var at = chatId.IndexOf('@');
        var left = at < 0 ? chatId : chatId[..at];
        return left.Length > 12 ? left[..6] + "…" + left[^4..] : left;
    }
}
