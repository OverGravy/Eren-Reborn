// Test di RomeTime: l'ora di Roma (con l'ora legale) e il modo di scrivere un momento per chi legge.

namespace Eren.Server.Tests;

public class RomeTimeTests
{
    [Fact]
    public void D_inverno_Roma_e_un_ora_avanti_a_UTC()
    {
        var moment = new DateTimeOffset(2026, 12, 19, 19, 30, 0, TimeSpan.Zero);

        Assert.Equal("sabato 19 dicembre alle 20:30", RomeTime.Describe(moment));
    }

    [Fact]
    public void D_estate_Roma_e_due_ore_avanti_a_UTC()
    {
        var moment = new DateTimeOffset(2027, 7, 10, 18, 0, 0, TimeSpan.Zero);

        Assert.Equal("sabato 10 luglio alle 20:00", RomeTime.Describe(moment));
    }

    [Fact]
    public void Il_giorno_della_settimana_e_calcolato_dal_codice_e_in_italiano()
    {
        Assert.Equal("lunedì 14 dicembre alle 11:00", RomeTime.Describe(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)));
        Assert.Equal("domenica 27 dicembre alle 00:30", RomeTime.Describe(new DateTimeOffset(2026, 12, 26, 23, 30, 0, TimeSpan.Zero))); // oltre la mezzanotte a Roma
    }

    [Fact]
    public void L_offset_di_chi_scrive_non_conta()
    {
        var utc = new DateTimeOffset(2026, 12, 19, 19, 30, 0, TimeSpan.Zero);
        var tokyo = new DateTimeOffset(2026, 12, 20, 4, 30, 0, TimeSpan.FromHours(9)); // lo stesso istante

        Assert.Equal(RomeTime.Describe(utc), RomeTime.Describe(tokyo));
    }
}
