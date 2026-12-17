// Test della dashboard dal punto di vista di un browser (fase 6): il server vero avviato in memoria, con database temporaneo e bridge finto.
// Si controllano le pagine e i file statici, chi può chiamare il server (solo 127.0.0.1), le foto profilo (solo per chat note) e le chat «viste di recente».

using System.Net;
using System.Net.Http.Json;
using Eren.Server.Dashboard;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Eren.Server.Tests;

public sealed class DashboardHttpTests : IAsyncLifetime
{
    private const string Registered = "120363000000000001@g.us";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"eren-dashboard-http-test-{Guid.NewGuid():N}");
    private readonly FakeChatInfoHandler _bridge = new() { Picture = Jpeg, Name = "Nome dal bridge" };
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production"); // come con «dotnet run»: i file di Blazor non arrivano da soli (ci pensa UseStaticWebAssets)
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Log:Directory"] = Path.Combine(_folder, "logs"),
                ["Database:Path"] = Path.Combine(_folder, "test.db"),
                ["LmStudio:Model"] = "modello-finto",
                ["LmStudio:ManageLmStudio"] = "false", // i test non devono MAI lanciare il vero lms
                ["Bot:SeedChats:0"] = Registered,
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<BridgeClient>().ConfigurePrimaryHttpMessageHandler(() => _bridge)); // il bridge finto, mai quello vero
        });
        _client = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private T Service<T>() where T : notnull => _factory.Services.GetRequiredService<T>();

    // ---------- le pagine ----------

    [Theory]
    [InlineData("/")]
    [InlineData("/chats")]
    [InlineData("/reminders")]
    [InlineData("/console/backend")]
    [InlineData("/console/bridge")]
    [InlineData("/settings/general")]
    [InlineData("/settings/model")]
    [InlineData("/settings/instructions")]
    [InlineData("/settings/look")]
    [InlineData("/about")]
    public async Task Ogni_pagina_della_dashboard_risponde_con_la_pagina_di_base(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.MediaType is { } type ? type : "");
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("<title>Eren · Dashboard</title>", html);
        Assert.Contains("_framework/blazor.web.js", html);
    }

    [Fact]
    public async Task Il_tema_e_la_palette_scelti_sono_gia_nella_prima_pagina_senza_lampeggi()
    {
        var before = await _client.GetStringAsync("/", TestContext.Current.CancellationToken);
        Assert.Contains("data-theme=\"auto\" data-palette=\"indigo\"", before);

        await Service<SettingsStore>().SetAsync(SettingKeys.Theme, "dark", TestContext.Current.CancellationToken);
        await Service<SettingsStore>().SetAsync(SettingKeys.Palette, "coral", TestContext.Current.CancellationToken);

        var after = await _client.GetStringAsync("/", TestContext.Current.CancellationToken);
        Assert.Contains("data-theme=\"dark\" data-palette=\"coral\"", after);
    }

    [Fact]
    public async Task Un_valore_strano_nel_database_non_finisce_nella_pagina()
    {
        await Service<SettingsStore>().SetAsync(SettingKeys.Theme, "\"><script>alert(1)</script>", TestContext.Current.CancellationToken);

        var html = await _client.GetStringAsync("/", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("<script>alert(1)", html);
        Assert.Contains("data-theme=\"auto\"", html);
    }

    [Theory]
    [InlineData("/dashboard.css", "text/css")]
    [InlineData("/dashboard.js", "javascript")]
    [InlineData("/_framework/blazor.web.js", "javascript")] // senza UseStaticWebAssets, fuori dallo sviluppo, questo dava 404 e la pagina restava vuota
    public async Task I_file_statici_della_dashboard_si_servono_anche_in_produzione(string path, string expectedType)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expectedType, response.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    // ---------- chi può chiamare il server ----------

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("192.168.1.10")]
    [InlineData("127.0.0.1.evil.com")]
    public async Task Un_host_diverso_da_127_0_0_1_o_localhost_si_rifiuta(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = host; // il trucco dei siti web che puntano un nome loro al tuo computer (DNS rebinding)

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("localhost:8001")]
    public async Task Gli_host_locali_si_accettano(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---------- le foto profilo ----------

    [Fact]
    public async Task La_foto_di_una_chat_registrata_si_serve_come_jpeg()
    {
        var response = await _client.GetAsync($"/avatar?chat_id={Uri.EscapeDataString(Registered)}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Jpeg, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("non-valido")]
    [InlineData("../../etc/passwd")]
    [InlineData("999999999999999999@g.us")] // valido nella forma, ma né registrato né visto di recente
    public async Task Per_un_id_sconosciuto_o_non_valido_non_si_chiede_niente_al_bridge(string chatId)
    {
        var response = await _client.GetAsync($"/avatar?chat_id={Uri.EscapeDataString(chatId)}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, _bridge.Requests); // la dashboard non fa da proxy verso WhatsApp per un id qualsiasi
    }

    [Fact]
    public async Task Senza_il_parametro_chat_id_la_foto_non_c_e()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/avatar", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Una_chat_vista_di_recente_ma_non_registrata_ha_la_sua_foto_per_il_dialogo_aggiungi()
    {
        Service<SeenChats>().Record("120363000000000009@g.us", null);

        var response = await _client.GetAsync("/avatar?chat_id=120363000000000009%40g.us", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Senza_foto_il_server_risponde_404_e_la_pagina_mostra_le_iniziali()
    {
        _bridge.Picture = null;

        var response = await _client.GetAsync($"/avatar?chat_id={Uri.EscapeDataString(Registered)}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Con_il_bridge_spento_la_foto_non_c_e_e_il_server_non_si_rompe()
    {
        _bridge.Down = true;

        var response = await _client.GetAsync($"/avatar?chat_id={Uri.EscapeDataString(Registered)}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------- chat viste di recente ----------

    private static object Incoming(string chatId, string text, string senderName = "Anna", string messageId = "m1") => new
    {
        chat_id = chatId, message_id = messageId, sender_id = "u1@lid", sender_name = senderName, text,
        file_path = (string?)null, reply_to_message_id = (string?)null, timestamp = 1780000000,
    };

    [Fact]
    public async Task Un_messaggio_di_una_chat_non_registrata_la_fa_comparire_tra_quelle_viste_ma_non_salva_niente()
    {
        const string stranger = "391234567890@s.whatsapp.net";

        (await _client.PostAsJsonAsync("/incoming", Incoming(stranger, "ciao, sono un estraneo con un testo segreto", "Marco Rossi"), TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var seen = Assert.Single(Service<SeenChats>().Recent());
        Assert.Equal((stranger, "Marco Rossi"), (seen.ChatId, seen.Name)); // solo id e nome: del testo non resta niente
        await using var db = await Service<Microsoft.EntityFrameworkCore.IDbContextFactory<ErenDb>>().CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Empty(db.Messages.Where(m => m.ChatId == stranger));
        Assert.Empty(db.Chats.Where(c => c.ChatId == stranger));
    }

    [Fact]
    public async Task Un_gruppo_non_registrato_si_propone_senza_nome_perche_il_nome_del_mittente_non_e_quello_del_gruppo()
    {
        (await _client.PostAsJsonAsync("/incoming", Incoming("120363000000000077@g.us", "ciao a tutti", "Anna"), TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        Assert.Null(Assert.Single(Service<SeenChats>().Recent()).Name);
    }

    [Fact]
    public async Task Un_ping_da_una_chat_non_registrata_risponde_e_la_propone_nel_dialogo_aggiungi()
    {
        var response = await _client.PostAsJsonAsync("/incoming", Incoming("391234567890@s.whatsapp.net", "!id", "Giulia"), TestContext.Current.CancellationToken);

        Assert.Equal("391234567890@s.whatsapp.net", (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken)).GetProperty("reply").GetString());
        Assert.Equal("Giulia", Assert.Single(Service<SeenChats>().Recent()).Name);
    }

    [Fact]
    public async Task Una_chat_registrata_non_finisce_tra_quelle_viste()
    {
        (await _client.PostAsJsonAsync("/incoming", Incoming(Registered, "buongiorno"), TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        Assert.Empty(Service<SeenChats>().Recent());
    }

    // ---------- i servizi della dashboard e la console ----------

    [Fact]
    public void Tutti_i_servizi_della_dashboard_si_possono_costruire()
    {
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        foreach (var type in new[]
        {
            typeof(ChatAdmin), typeof(SettingsAdmin), typeof(ReminderAdmin), typeof(StatsService), typeof(ModelAdmin), typeof(SystemStatus),
            typeof(AvatarService), typeof(SeenChats), typeof(RuntimeStats), typeof(WorkGate), typeof(LogBuffer), typeof(SettingsStore),
            typeof(Toasts), typeof(BridgeLogTail),
        })
            Assert.NotNull(services.GetRequiredService(type));
    }

    [Fact]
    public void Gli_avvisi_sono_uno_per_scheda_del_browser_cioe_uno_per_circuito()
    {
        using var first = _factory.Services.CreateScope();
        using var second = _factory.Services.CreateScope();

        Assert.NotSame(first.ServiceProvider.GetRequiredService<Toasts>(), second.ServiceProvider.GetRequiredService<Toasts>());
        Assert.Same(first.ServiceProvider.GetRequiredService<SeenChats>(), second.ServiceProvider.GetRequiredService<SeenChats>());
    }

    [Fact]
    public void Il_log_del_backend_finisce_anche_nella_console_della_dashboard()
    {
        var lines = Service<LogBuffer>().Snapshot();

        Assert.Contains(lines, l => l.Message.Contains("Avvio del server"));
    }

    [Fact]
    public async Task Il_log_non_contiene_il_testo_dei_messaggi_nemmeno_nella_console_della_dashboard()
    {
        (await _client.PostAsJsonAsync("/incoming", Incoming(Registered, "FRASE-SEGRETA-DA-NON-LOGGARE", messageId: "m77"), TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/incoming", Incoming("391234567890@s.whatsapp.net", "ALTRA-FRASE-SEGRETA", messageId: "m78"), TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        Assert.DoesNotContain(Service<LogBuffer>().Snapshot(), l => l.Message.Contains("SEGRETA"));
    }
}
