// L'ora di Roma in un punto solo: il fuso, la lingua italiana e il modo di scrivere un momento per chi legge ("sabato 19 dicembre alle 20:30").
// Le date si salvano in UTC (secondi Unix); a Roma si convertono solo per mostrarle o per leggere ciò che scrive il modello.

using System.Globalization;

namespace Eren.Server;

public static class RomeTime
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome");
    public static readonly CultureInfo Culture = new("it-IT");

    public static DateTimeOffset ToRome(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, Zone);

    /// <summary>"sabato 19 dicembre alle 20:30": il giorno della settimana lo calcola il codice (il modello sbaglia).</summary>
    public static string Describe(DateTimeOffset moment)
    {
        var local = ToRome(moment);
        return $"{local.ToString("dddd d MMMM", Culture)} alle {local:HH:mm}";
    }
}
