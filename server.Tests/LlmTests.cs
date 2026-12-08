// Prove dell'Llm e di LmStudio. Le prove "esplicite" usano LM Studio VERO: dotnet test le salta sempre, si lanciano solo a mano.
//   EREN_TEST_MODEL=qwen/qwen3.5-9b dotnet test -- --explicit only

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

public class LlmTests
{
    private static (Llm Llm, LmStudio LmStudio) Create(LmStudioSettings settings)
    {
        var options = Options.Create(settings);
        var lmStudio = new LmStudio(options, NullLogger<LmStudio>.Instance);
        return (new Llm(options, lmStudio, NullLogger<Llm>.Instance), lmStudio);
    }

    private static string RealModel => Environment.GetEnvironmentVariable("EREN_TEST_MODEL") ?? "qwen/qwen3.5-9b";

    [Fact(Explicit = true)]
    public async Task Il_modello_vero_risponde_a_una_domanda_semplice()
    {
        var (llm, _) = Create(new LmStudioSettings { Model = RealModel });
        var reply = await llm.CompleteAsync(
            [new LlmMessage(LlmRole.System, "Rispondi in italiano, con una sola parola."),
             new LlmMessage(LlmRole.User, "Di che colore è il cielo in una giornata serena?")],
            thinking: false, TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(reply.Text));
        Assert.True(reply.OutputTokens > 0);
    }

    [Fact(Explicit = true)]
    public async Task LmStudio_vero_carica_il_modello_da_solo_e_poi_il_modello_risponde()
    {
        // ATTENZIONE: scarica i modelli caricati in LM Studio e ricarica quello di prova con i parametri delle impostazioni
        var (llm, lmStudio) = Create(new LmStudioSettings { Model = RealModel });
        await lmStudio.EnsureReadyAsync(TestContext.Current.CancellationToken);
        await lmStudio.EnsureReadyAsync(TestContext.Current.CancellationToken); // la seconda volta è già tutto pronto: non deve ricaricare

        var reply = await llm.CompleteAsync([new LlmMessage(LlmRole.User, "Rispondi solo: ok")], thinking: false, TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(reply.Text));
    }

    [Fact(Explicit = true)]
    public async Task Llm_con_modello_scaricato_lo_ricarica_da_solo_e_risponde()
    {
        // ATTENZIONE: prima della prova scarica i modelli di LM Studio (lms unload --all); il modello viene poi ricaricato dall'Llm
        var (llm, _) = Create(new LmStudioSettings { Model = RealModel });
        var unload = System.Diagnostics.Process.Start("lms", ["unload", "--all"])!;
        await unload.WaitForExitAsync(TestContext.Current.CancellationToken);

        var reply = await llm.CompleteAsync([new LlmMessage(LlmRole.User, "Rispondi solo: ok")], thinking: false, TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(reply.Text));
    }

    [Fact(Explicit = true)]
    public async Task Llm_con_un_altro_modello_caricato_carica_quello_scelto()
    {
        // ATTENZIONE: scarica i modelli di LM Studio e carica un ALTRO modello (EREN_TEST_OTHER_MODEL); poi l'Llm deve sostituirlo con quello scelto
        var other = Environment.GetEnvironmentVariable("EREN_TEST_OTHER_MODEL") ?? "granite-4.2-8b";
        await RunLmsAsync("unload", "--all");
        await RunLmsAsync("load", other, "--context-length", "4096", "--yes");

        var (llm, _) = Create(new LmStudioSettings { Model = RealModel });
        var reply = await llm.CompleteAsync([new LlmMessage(LlmRole.User, "Rispondi solo: ok")], thinking: false, TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(reply.Text));
        var loaded = await RunLmsAsync("ps", "--json");
        Assert.Contains(RealModel, loaded);
        Assert.DoesNotContain(other, loaded);
    }

    // lancia il vero comando lms e restituisce il suo output (solo per le prove esplicite)
    private static async Task<string> RunLmsAsync(params string[] arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo("lms") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return output;
    }

    [Fact]
    public async Task LM_Studio_spento_diventa_LlmException()
    {
        // porta 1 su 127.0.0.1: nessuno ascolta. ManageLmStudio=false: il test non deve MAI lanciare il vero comando lms
        var (llm, _) = Create(new LmStudioSettings { Model = "x", BaseUrl = "http://127.0.0.1:1/v1", ManageLmStudio = false });

        await Assert.ThrowsAsync<LlmException>(() =>
            llm.CompleteAsync([new LlmMessage(LlmRole.User, "ciao")], thinking: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LmStudio_si_rifiuta_di_gestire_un_indirizzo_non_locale()
    {
        var (_, lmStudio) = Create(new LmStudioSettings { Model = "x", BaseUrl = "http://example.com/v1" });

        await Assert.ThrowsAsync<LlmException>(() => lmStudio.EnsureReadyAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Comando_lms_inesistente_diventa_LlmException()
    {
        var (_, lmStudio) = Create(new LmStudioSettings { Model = "x", LmsCommand = "comando-che-non-esiste-eren" });

        await Assert.ThrowsAsync<LlmException>(() => lmStudio.EnsureReadyAsync(TestContext.Current.CancellationToken));
    }
}