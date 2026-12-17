// Test del livello dati della dashboard (fase 6): le impostazioni globali, le operazioni sulle chat (aggiungi, modifica, rimuovi), le istruzioni
// con il «ripristina», i promemoria, i numeri della Home e il passaggio da un database della fase 5. Il database è sempre TEMPORANEO.

using Eren.Server.Dashboard;
using Eren.Server.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eren.Server.Tests;

public class DashboardDataTests : IAsyncLifetime
{
    private const string Group = "120363000000000001@g.us";
    private const string OtherGroup = "120363000000000002@g.us";
    private const string Contact = "391111111111@s.whatsapp.net";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"eren-dashboard-test-{Guid.NewGuid():N}");
    private string DatabaseFile => Path.Combine(_folder, "test.db");
    private ServiceProvider _services = null!;
    private IDbContextFactory<ErenDb> _dbFactory = null!;
    private SettingsStore _settings = null!;
    private readonly BotSettings _bot = new();
    private readonly SeenChats _seen = new();

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _services = new ServiceCollection().AddDbContextFactory<ErenDb>(o => o.UseSqlite($"Data Source={DatabaseFile}")).BuildServiceProvider();
        _dbFactory = _services.GetRequiredService<IDbContextFactory<ErenDb>>();
        await ErenDb.MigrateAsync(_dbFactory);
        _settings = new SettingsStore(_dbFactory);
        await InsertAsync(new Sender { SenderId = "u1@lid", Name = "Anna" }); // chi scrive i messaggi di prova (i messaggi hanno una chiave esterna sul mittente)
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    // ---------- gli oggetti da provare, montati come nel server ----------

    private ChatAdmin NewChatAdmin(BotSettings? bot = null)
    {
        var bridge = new BridgeClient(new HttpClient(new FakeChatInfoHandler { Down = true }) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);
        var avatars = new AvatarService(bridge, Options.Create(new DatabaseSettings { Path = DatabaseFile }), NullLogger<AvatarService>.Instance, TimeProvider.System);
        return new ChatAdmin(_dbFactory, _settings, Options.Create(bot ?? _bot), avatars, _seen, NullLogger<ChatAdmin>.Instance);
    }

    private (SettingsAdmin Admin, Prompts Prompts) NewSettingsAdmin()
    {
        var prompts = new Prompts(TestToolRules.File, _settings); // il tool_rules.txt vero più le sezioni degli strumenti finti
        var admin = new SettingsAdmin(_settings, prompts, [new AddTool(), new BrokenTool()], Options.Create(_bot), NullLogger<SettingsAdmin>.Instance);
        return (admin, prompts);
    }

    private static Chat NewChat(string chatId, string? name = null) => new()
    {
        ChatId = chatId, Kind = chatId.EndsWith("@g.us") ? "group" : "private", Name = name, ReplyMode = "name", BotName = "Eren",
        SystemPrompt = "prompt", ErrorReply = "errore", ReminderLeadMinutes = 30,
    };

    private async Task InsertAsync(params object[] entities)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        db.AddRange(entities);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static Message Msg(string chatId, string id, long timestamp, bool fromBot = false, string body = "testo") =>
        new() { MessageId = id, ChatId = chatId, SenderId = fromBot ? null : "u1@lid", Body = body, Timestamp = timestamp, FromBot = fromBot };

    private static Reminder Rem(string chatId, string text = "Cena", long remindAt = 2_000_000_000, string status = ReminderStatus.Pending) =>
        new() { ChatId = chatId, Text = text, EventAt = remindAt + 1800, RemindAt = remindAt, Status = status };

    private async Task<int> CountAsync<T>() where T : class
    {
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        return await db.Set<T>().CountAsync(TestContext.Current.CancellationToken);
    }

    // =====================================================================================================================================
    // SettingsStore: le impostazioni globali nel database
    // =====================================================================================================================================

    [Fact]
    public void Una_chiave_mai_scritta_e_null_e_si_legge_come_numero_solo_se_lo_e()
    {
        Assert.Null(_settings.Get("non.esiste"));
        Assert.Null(_settings.GetInt("non.esiste"));
    }

    [Fact]
    public async Task Un_valore_scritto_si_rilegge_anche_da_un_oggetto_nuovo_cioe_dopo_un_riavvio()
    {
        await _settings.SetAsync(SettingKeys.InitialReminderLeadMinutes, "45", TestContext.Current.CancellationToken);
        await _settings.SetAsync(SettingKeys.Theme, "dark", TestContext.Current.CancellationToken);

        Assert.Equal(45, _settings.GetInt(SettingKeys.InitialReminderLeadMinutes));
        var afterRestart = new SettingsStore(_dbFactory); // niente memoria condivisa: legge dal database
        Assert.Equal("dark", afterRestart.Get(SettingKeys.Theme));
        Assert.Equal(45, afterRestart.GetInt(SettingKeys.InitialReminderLeadMinutes));
    }

    [Fact]
    public async Task Un_numero_scritto_male_non_e_un_numero()
    {
        await _settings.SetAsync(SettingKeys.InitialReminderLeadMinutes, "tanti", TestContext.Current.CancellationToken);

        Assert.Equal("tanti", _settings.Get(SettingKeys.InitialReminderLeadMinutes));
        Assert.Null(_settings.GetInt(SettingKeys.InitialReminderLeadMinutes)); // chi lo usa ricade sul valore di appsettings
    }

    [Fact]
    public async Task Scrivere_null_toglie_la_riga_e_avvisa_chi_ascolta()
    {
        var changed = new List<string>();
        _settings.Changed += changed.Add;
        await _settings.SetAsync(SettingKeys.Palette, "teal", TestContext.Current.CancellationToken);

        await _settings.SetAsync(SettingKeys.Palette, null, TestContext.Current.CancellationToken);

        Assert.Null(_settings.Get(SettingKeys.Palette));
        Assert.Equal(0, await CountAsync<Setting>()); // la riga non c'è più: torna il valore predefinito
        Assert.Equal([SettingKeys.Palette, SettingKeys.Palette], changed);
    }

    [Fact]
    public async Task Cambiare_due_volte_lo_stesso_valore_tiene_una_riga_sola()
    {
        await _settings.SetAsync(SettingKeys.Theme, "dark", TestContext.Current.CancellationToken);
        await _settings.SetAsync(SettingKeys.Theme, "light", TestContext.Current.CancellationToken);

        Assert.Equal(1, await CountAsync<Setting>());
        Assert.Equal("light", _settings.Get(SettingKeys.Theme));
    }

    [Fact]
    public async Task I_valori_iniziali_vengono_da_appsettings_finche_la_dashboard_non_li_cambia()
    {
        var bot = new BotSettings { InitialBotName = "Pippo", InitialErrorReply = "Riprova", InitialReminderLeadMinutes = 10 };

        var fromFiles = _settings.Initial(bot);
        Assert.Equal(("Pippo", "Riprova", 10), (fromFiles.BotName, fromFiles.ErrorReply, fromFiles.ReminderLeadMinutes));
        Assert.False(string.IsNullOrWhiteSpace(fromFiles.Prompt)); // il prompt iniziale è il contenuto del file indicato in appsettings

        await _settings.SetAsync(SettingKeys.InitialBotName, "Tizio", TestContext.Current.CancellationToken);
        await _settings.SetAsync(SettingKeys.InitialPrompt, "Prompt della dashboard", TestContext.Current.CancellationToken);
        var fromDashboard = _settings.Initial(bot);
        Assert.Equal(("Tizio", "Riprova", 10, "Prompt della dashboard"), (fromDashboard.BotName, fromDashboard.ErrorReply, fromDashboard.ReminderLeadMinutes, fromDashboard.Prompt));
    }

    // =====================================================================================================================================
    // ChatAdmin: aggiungere una chat
    // =====================================================================================================================================

    [Fact]
    public async Task Un_gruppo_nuovo_risponde_per_nome_e_un_contatto_sempre_con_i_valori_iniziali()
    {
        var admin = NewChatAdmin(new BotSettings { InitialBotName = "Pippo", InitialErrorReply = "Errore X", InitialReminderLeadMinutes = 20 });

        Assert.True((await admin.AddAsync(Group, "Cena", TestContext.Current.CancellationToken)).Ok);
        Assert.True((await admin.AddAsync(Contact, null, TestContext.Current.CancellationToken)).Ok);

        var group = (await admin.GetAsync(Group, TestContext.Current.CancellationToken))!;
        Assert.Equal(("group", "name", "Pippo", "Errore X", 20, "Cena"), (group.Kind, group.ReplyMode, group.BotName, group.ErrorReply, group.ReminderLeadMinutes, group.Name));
        Assert.False(string.IsNullOrWhiteSpace(group.SystemPrompt));
        var contact = (await admin.GetAsync(Contact, TestContext.Current.CancellationToken))!;
        Assert.Equal(("private", "always", null), (contact.Kind, contact.ReplyMode, contact.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456")]
    [InlineData("@g.us")]
    [InlineData("persona@gmail.com")]
    [InlineData("12345@g.us.fake")]
    public async Task Un_id_non_valido_si_rifiuta_e_non_crea_niente(string chatId)
    {
        var result = await NewChatAdmin().AddAsync(chatId, "Nome", TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains("id", result.Message);
        Assert.Equal(0, await CountAsync<Chat>());
    }

    [Fact]
    public async Task Una_chat_gia_registrata_non_si_aggiunge_due_volte()
    {
        var admin = NewChatAdmin();
        await admin.AddAsync(Group, "Prima", TestContext.Current.CancellationToken);

        var second = await admin.AddAsync(Group, "Seconda", TestContext.Current.CancellationToken);

        Assert.False(second.Ok);
        Assert.Equal("Prima", (await admin.GetAsync(Group, TestContext.Current.CancellationToken))!.Name); // la prima resta com'era
    }

    [Fact]
    public async Task Il_nome_si_pulisce_e_un_nome_vuoto_o_troppo_lungo_si_gestisce()
    {
        var admin = NewChatAdmin();

        await admin.AddAsync(Group, "  Cena  ", TestContext.Current.CancellationToken);
        await admin.AddAsync(OtherGroup, "   ", TestContext.Current.CancellationToken);
        var tooLong = await admin.AddAsync(Contact, new string('x', ChatAdmin.MaxName + 1), TestContext.Current.CancellationToken);

        Assert.Equal("Cena", (await admin.GetAsync(Group, TestContext.Current.CancellationToken))!.Name);
        Assert.Null((await admin.GetAsync(OtherGroup, TestContext.Current.CancellationToken))!.Name); // vuoto = nessun nome
        Assert.False(tooLong.Ok);
        Assert.Null(await admin.GetAsync(Contact, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Le_chat_nuove_usano_i_valori_della_dashboard_e_quelle_vecchie_restano_come_erano()
    {
        var admin = NewChatAdmin();
        await admin.AddAsync(Group, null, TestContext.Current.CancellationToken);

        await _settings.SetAsync(SettingKeys.InitialBotName, "Nuovo nome", TestContext.Current.CancellationToken);
        await _settings.SetAsync(SettingKeys.InitialReminderLeadMinutes, "5", TestContext.Current.CancellationToken);
        await admin.AddAsync(OtherGroup, null, TestContext.Current.CancellationToken);

        var old = (await admin.GetAsync(Group, TestContext.Current.CancellationToken))!;
        var created = (await admin.GetAsync(OtherGroup, TestContext.Current.CancellationToken))!;
        Assert.Equal(("Eren", 30), (old.BotName, old.ReminderLeadMinutes));
        Assert.Equal(("Nuovo nome", 5), (created.BotName, created.ReminderLeadMinutes));
    }

    // ---------- Bot:SeedChats: solo al primo avvio ----------

    [Fact]
    public async Task Le_chat_del_file_si_creano_solo_se_il_database_non_ne_ha_nessuna()
    {
        var created = await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [Group, Contact, Group] }, _settings); // un id ripetuto conta una volta

        Assert.Equal(2, created);
        Assert.Equal(2, await CountAsync<Chat>());
    }

    [Fact]
    public async Task Una_chat_rimossa_dalla_dashboard_non_rinasce_al_riavvio_anche_se_e_ancora_nel_file()
    {
        var bot = new BotSettings { SeedChats = [Group, OtherGroup, Contact] };
        await ErenDb.SeedChatsAsync(_dbFactory, bot, _settings);              // primo avvio: le tre chat del file
        await NewChatAdmin().RemoveAsync(Contact, deleteMessages: false, TestContext.Current.CancellationToken);

        var secondStart = await ErenDb.SeedChatsAsync(_dbFactory, bot, _settings); // riavvio con lo stesso file

        Assert.Equal(0, secondStart);
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal([Group, OtherGroup], await db.Chats.Select(c => c.ChatId).OrderBy(id => id).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Un_id_aggiunto_al_file_dopo_il_primo_avvio_non_crea_niente()
    {
        await NewChatAdmin().AddAsync(Group, "Aggiunta dalla dashboard", TestContext.Current.CancellationToken);

        var created = await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings { SeedChats = [OtherGroup, Contact] }, _settings);

        Assert.Equal(0, created);
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal([Group], await db.Chats.Select(c => c.ChatId).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Se_si_tolgono_tutte_le_chat_al_riavvio_tornano_quelle_del_file_come_a_un_primo_avvio()
    {
        var bot = new BotSettings { SeedChats = [Group] };
        await ErenDb.SeedChatsAsync(_dbFactory, bot, _settings);
        await NewChatAdmin().RemoveAsync(Group, deleteMessages: false, TestContext.Current.CancellationToken);

        Assert.Equal(1, await ErenDb.SeedChatsAsync(_dbFactory, bot, _settings)); // database senza chat = primo avvio
    }

    [Fact]
    public async Task Senza_un_elenco_nel_file_non_si_crea_niente()
    {
        Assert.Equal(0, await ErenDb.SeedChatsAsync(_dbFactory, new BotSettings(), _settings));
        Assert.Equal(0, await CountAsync<Chat>());
    }

    [Fact]
    public async Task Registrare_una_chat_la_toglie_da_quelle_viste_di_recente()
    {
        _seen.Record(Group, "Cena");
        Assert.True(_seen.Contains(Group));

        await NewChatAdmin().AddAsync(Group, "Cena", TestContext.Current.CancellationToken);

        Assert.False(_seen.Contains(Group));
    }

    // =====================================================================================================================================
    // ChatAdmin: modificare le impostazioni di una chat
    // =====================================================================================================================================

    private static ChatEdit Edit(string chatId = Group, string? name = "Nome", string mode = "name", string bot = "Eren", string prompt = "Prompt", string error = "Errore", int lead = 30) =>
        new(chatId, name, mode, bot, prompt, error, lead);

    public static TheoryData<ChatEdit, string> ModificheNonValide => new()
    {
        { Edit(name: new string('x', ChatAdmin.MaxName + 1)), "nome è troppo lungo" },
        { Edit(mode: "mai"), "modalità" },
        { Edit(bot: ""), "nome del bot" },
        { Edit(bot: "   "), "nome del bot" },
        { Edit(bot: new string('x', ChatAdmin.MaxBotName + 1)), "nome del bot" },
        { Edit(bot: "Due\nrighe"), "nome del bot" },
        { Edit(error: ""), "frase d'errore" },
        { Edit(error: new string('x', ChatAdmin.MaxErrorReply + 1)), "frase d'errore" },
        { Edit(prompt: " "), "prompt" },
        { Edit(prompt: new string('x', ChatAdmin.MaxPrompt + 1)), "prompt" },
        { Edit(lead: -1), "anticipo" },
        { Edit(lead: ChatAdmin.MaxLeadMinutes + 1), "anticipo" },
    };

    [Theory]
    [MemberData(nameof(ModificheNonValide))]
    public async Task Una_modifica_non_valida_si_rifiuta_con_il_motivo_e_non_cambia_niente(ChatEdit edit, string expectedInMessage)
    {
        await InsertAsync(NewChat(Group, "Originale"));

        var result = await NewChatAdmin().UpdateAsync(edit, TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains(expectedInMessage, result.Message);
        var chat = (await NewChatAdmin().GetAsync(Group, TestContext.Current.CancellationToken))!;
        Assert.Equal(("Originale", "prompt", 30), (chat.Name, chat.SystemPrompt, chat.ReminderLeadMinutes));
    }

    [Fact]
    public async Task Una_modifica_valida_si_salva_ripulita_e_non_tocca_le_altre_chat()
    {
        await InsertAsync(NewChat(Group, "Originale"), NewChat(OtherGroup, "Altra"));

        var result = await NewChatAdmin().UpdateAsync(Edit(name: "  ", mode: "always", bot: " Pippo ", prompt: " Nuovo prompt ", error: " Oh no ", lead: 0), TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        var admin = NewChatAdmin();
        var chat = (await admin.GetAsync(Group, TestContext.Current.CancellationToken))!;
        Assert.Equal((null, "always", "Pippo", "Nuovo prompt", "Oh no", 0), (chat.Name, chat.ReplyMode, chat.BotName, chat.SystemPrompt, chat.ErrorReply, chat.ReminderLeadMinutes));
        var other = (await admin.GetAsync(OtherGroup, TestContext.Current.CancellationToken))!;
        Assert.Equal(("Altra", "prompt"), (other.Name, other.SystemPrompt));
        Assert.Equal("group", chat.Kind); // il tipo non si cambia da qui
    }

    [Fact]
    public async Task Modificare_una_chat_che_non_c_e_piu_da_un_errore()
    {
        var result = await NewChatAdmin().UpdateAsync(Edit(), TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal(0, await CountAsync<Chat>());
    }

    // =====================================================================================================================================
    // ChatAdmin: rimuovere una chat
    // =====================================================================================================================================

    private async Task PrepareTwoChatsWithDataAsync()
    {
        await InsertAsync(NewChat(Group, "Cena"), NewChat(OtherGroup, "Altra"));
        await InsertAsync(Msg(Group, "a1", 1_780_000_000), Msg(Group, "a2", 1_780_000_010, fromBot: true), Msg(OtherGroup, "b1", 1_780_000_020));
        await InsertAsync(Rem(Group, "della cena"), Rem(OtherGroup, "dell'altra"));
    }

    [Fact]
    public async Task Rimuovere_una_chat_tenendo_i_messaggi_cancella_chat_e_promemoria_ma_non_i_messaggi()
    {
        await PrepareTwoChatsWithDataAsync();

        var result = await NewChatAdmin().RemoveAsync(Group, deleteMessages: false, TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal([OtherGroup], await db.Chats.Select(c => c.ChatId).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["dell'altra"], await db.Reminders.Select(r => r.Text).ToListAsync(TestContext.Current.CancellationToken)); // i promemoria se ne vanno con la chat
        Assert.Equal(3, await db.Messages.CountAsync(TestContext.Current.CancellationToken)); // i messaggi restano: la storia riappare se la chat si riaggiunge
    }

    [Fact]
    public async Task Rimuovere_una_chat_con_i_messaggi_cancella_solo_i_suoi()
    {
        await PrepareTwoChatsWithDataAsync();

        var result = await NewChatAdmin().RemoveAsync(Group, deleteMessages: true, TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["b1"], await db.Messages.Select(m => m.MessageId).ToListAsync(TestContext.Current.CancellationToken)); // l'altra chat non perde niente
        Assert.Equal([OtherGroup], await db.Chats.Select(c => c.ChatId).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Il_messaggio_di_esito_dice_quanti_promemoria_e_messaggi_ci_sono_stati()
    {
        await PrepareTwoChatsWithDataAsync();

        var kept = await NewChatAdmin().RemoveAsync(Group, deleteMessages: false, TestContext.Current.CancellationToken);

        Assert.Contains("1 promemoria", kept.Message);
        Assert.Contains("2 messaggi restano", kept.Message);
    }

    [Fact]
    public async Task Rimuovere_una_chat_che_non_c_e_da_un_errore_e_non_cancella_niente()
    {
        await PrepareTwoChatsWithDataAsync();

        var result = await NewChatAdmin().RemoveAsync("999@g.us", deleteMessages: true, TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal(3, await CountAsync<Message>());
        Assert.Equal(2, await CountAsync<Chat>());
    }

    [Fact]
    public async Task Riaggiungendo_la_chat_si_ritrovano_i_vecchi_messaggi()
    {
        await PrepareTwoChatsWithDataAsync();
        var admin = NewChatAdmin();
        await admin.RemoveAsync(Group, deleteMessages: false, TestContext.Current.CancellationToken);

        await admin.AddAsync(Group, "Cena di nuovo", TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, await db.Messages.CountAsync(m => m.ChatId == Group, TestContext.Current.CancellationToken));
    }

    // =====================================================================================================================================
    // ChatAdmin: l'elenco con i numeri
    // =====================================================================================================================================

    [Fact]
    public async Task L_elenco_ha_i_numeri_di_ogni_chat_e_mette_prima_quella_piu_attiva()
    {
        await InsertAsync(NewChat(Group, "Vecchia"), NewChat(OtherGroup, "Recente"), NewChat(Contact, "Muta"));
        await InsertAsync(Msg(Group, "a1", 1_000), Msg(Group, "a2", 2_000), Msg(OtherGroup, "b1", 9_000));
        await InsertAsync(Rem(Group, "uno"), Rem(Group, "due"), Rem(Group, "inviato", status: ReminderStatus.Sent), Rem(OtherGroup, "tre", status: ReminderStatus.Cancelled));

        var rows = await NewChatAdmin().ListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["Recente", "Vecchia", "Muta"], rows.Select(r => r.Chat.Name)); // per ultima attività; chi non ha scritto mai va in fondo
        Assert.Equal([(1, 9_000L, 0), (2, 2_000L, 2), (0, 0L, 0)], rows.Select(r => (r.Messages, r.LastMessageAt ?? 0, r.PendingReminders)));
    }

    // =====================================================================================================================================
    // SettingsAdmin: valori delle chat nuove, istruzioni generali, aspetto
    // =====================================================================================================================================

    [Fact]
    public async Task I_valori_delle_chat_nuove_si_salvano_ripuliti_e_con_gli_stessi_limiti_di_una_chat()
    {
        var (admin, _) = NewSettingsAdmin();

        var ok = await admin.SaveInitialAsync(new InitialValues(" Pippo ", " Errore ", " Prompt nuovo ", 15), TestContext.Current.CancellationToken);
        var bad = await admin.SaveInitialAsync(new InitialValues("Pippo", "Errore", "Prompt", ChatAdmin.MaxLeadMinutes + 1), TestContext.Current.CancellationToken);

        Assert.True(ok.Ok);
        Assert.Equal(new InitialValues("Pippo", "Errore", "Prompt nuovo", 15), admin.Initial());
        Assert.False(bad.Ok);
        Assert.Equal(15, admin.Initial().ReminderLeadMinutes); // il rifiutato non ha cambiato niente
    }

    [Fact]
    public async Task Un_valore_iniziale_non_valido_non_scrive_neanche_una_riga()
    {
        var (admin, _) = NewSettingsAdmin();

        var result = await admin.SaveInitialAsync(new InitialValues("", "Errore", "Prompt", 30), TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal(0, await CountAsync<Setting>());
    }

    [Fact]
    public async Task Le_regole_generali_personalizzate_vincono_sul_file_e_il_ripristino_le_toglie()
    {
        var (admin, prompts) = NewSettingsAdmin();
        Assert.False(admin.ChatRules().Custom);
        var chat = NewChat(Group);
        var now = new DateTimeOffset(2026, 12, 8, 20, 0, 0, TimeSpan.Zero);

        await admin.SaveChatRulesAsync("Regole di prova: rispondi sempre in rima.", TestContext.Current.CancellationToken);

        Assert.True(admin.ChatRules().Custom);
        var custom = prompts.Build(chat, [], now)[0].Text;
        Assert.Contains("rispondi sempre in rima", custom);
        Assert.DoesNotContain("Regole generali:", custom); // quelle del file sono state sostituite

        await admin.RestoreChatRulesAsync(TestContext.Current.CancellationToken);

        Assert.False(admin.ChatRules().Custom);
        var restored = prompts.Build(chat, [], now)[0].Text;
        Assert.Contains("Regole generali:", restored);
        Assert.DoesNotContain("in rima", restored);
    }

    [Fact]
    public async Task Salvare_regole_uguali_a_quelle_di_partenza_non_e_una_personalizzazione()
    {
        var (admin, _) = NewSettingsAdmin();

        await admin.SaveChatRulesAsync(admin.DefaultChatRules + "\n", TestContext.Current.CancellationToken); // stesso testo, solo un a capo in più

        Assert.False(admin.ChatRules().Custom);
        Assert.Equal(0, await CountAsync<Setting>()); // se il file cambia con un aggiornamento, il bot lo segue
    }

    [Fact]
    public async Task Regole_generali_vuote_o_troppo_lunghe_si_rifiutano()
    {
        var (admin, _) = NewSettingsAdmin();

        var empty = await admin.SaveChatRulesAsync("   ", TestContext.Current.CancellationToken);
        var tooLong = await admin.SaveChatRulesAsync(new string('x', SettingsAdmin.MaxChatRules + 1), TestContext.Current.CancellationToken);

        Assert.False(empty.Ok);
        Assert.False(tooLong.Ok);
        Assert.Equal(0, await CountAsync<Setting>());
    }

    [Fact]
    public async Task Le_regole_degli_strumenti_senza_una_sezione_si_rifiutano_elencando_cosa_manca()
    {
        var (admin, _) = NewSettingsAdmin();
        var withoutOne = admin.DefaultToolRules.Replace("## broken breve", "## qualcos'altro");

        var result = await admin.SaveToolRulesAsync(withoutOne, TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Contains("broken breve", result.Message);
        Assert.DoesNotContain("add_numbers", result.Message); // le altre sezioni ci sono
        Assert.False(admin.ToolRules().Custom);
    }

    [Fact]
    public async Task Le_regole_degli_strumenti_complete_si_salvano_e_il_prompt_le_usa()
    {
        var (admin, prompts) = NewSettingsAdmin();
        var edited = admin.DefaultToolRules.Replace("## generale", "## generale\nREGOLA-NUOVA-DI-PROVA");
        var tool = new AddTool();

        var result = await admin.SaveToolRulesAsync(edited, TestContext.Current.CancellationToken);

        Assert.True(result.Ok);
        Assert.True(admin.ToolRules().Custom);
        var system = prompts.Build(NewChat(Group), [], DateTimeOffset.UtcNow, [new SelectedTool(tool, Strong: true)])[0].Text;
        Assert.Contains("REGOLA-NUOVA-DI-PROVA", system);

        await admin.RestoreToolRulesAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("REGOLA-NUOVA-DI-PROVA", prompts.Build(NewChat(Group), [], DateTimeOffset.UtcNow, [new SelectedTool(tool, Strong: true)])[0].Text);
    }

    [Fact]
    public void I_nomi_degli_strumenti_per_le_regole_sono_quelli_registrati()
    {
        var (admin, _) = NewSettingsAdmin();

        Assert.Equal(["add_numbers", "broken"], admin.ToolNames);
    }

    [Theory]
    [InlineData("rosso", "indigo")]
    [InlineData("dark", "arcobaleno")]
    [InlineData("", "")]
    public async Task Tema_o_palette_sconosciuti_si_rifiutano(string theme, string palette)
    {
        var (admin, _) = NewSettingsAdmin();

        var result = await admin.SaveLookAsync(theme, palette, TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal(0, await CountAsync<Setting>());
    }

    [Fact]
    public async Task Tema_e_palette_validi_si_salvano()
    {
        var (admin, _) = NewSettingsAdmin();

        await admin.SaveLookAsync("dark", "coral", TestContext.Current.CancellationToken);

        Assert.Equal(("dark", "coral"), (_settings.Get(SettingKeys.Theme), _settings.Get(SettingKeys.Palette)));
    }

    [Fact]
    public void Un_valore_strano_nel_database_torna_al_predefinito()
    {
        Assert.Equal("auto", Look.Theme("<script>"));
        Assert.Equal("indigo", Look.Palette("verde-acido"));
        Assert.Equal("auto", Look.Theme(null));
    }

    // =====================================================================================================================================
    // ReminderAdmin: lo storico dei promemoria
    // =====================================================================================================================================

    private ReminderAdmin NewReminderAdmin()
    {
        var bridge = new BridgeClient(new HttpClient(new FakeBridgeHandler()) { BaseAddress = new Uri("http://127.0.0.1:3001") }, NullLogger<BridgeClient>.Instance);
        var service = new ReminderService(_dbFactory, bridge, TimeProvider.System, NullLogger<ReminderService>.Instance);
        return new ReminderAdmin(_dbFactory, service, NullLogger<ReminderAdmin>.Instance);
    }

    [Fact]
    public async Task Lo_storico_mette_in_cima_quelli_in_attesa_dal_piu_vicino_poi_gli_altri_dal_piu_recente()
    {
        await InsertAsync(NewChat(Group, "Cena"), NewChat(Contact));
        await InsertAsync(
            Rem(Group, "sent-vecchio", 1_000, ReminderStatus.Sent), Rem(Group, "sent-recente", 5_000, ReminderStatus.Sent),
            Rem(Group, "attesa-lontano", 9_000), Rem(Group, "attesa-vicino", 2_000), Rem(Contact, "annullato", 3_000, ReminderStatus.Cancelled));

        var (rows, total) = await NewReminderAdmin().ListAsync(null, null, 0, TestContext.Current.CancellationToken);

        Assert.Equal(5, total);
        Assert.Equal(["attesa-vicino", "attesa-lontano", "sent-recente", "annullato", "sent-vecchio"], rows.Select(r => r.Reminder.Text));
        Assert.Equal("Cena", rows[0].ChatLabel);
        Assert.Equal(Contact, rows.Single(r => r.Reminder.Text == "annullato").ChatLabel); // senza nome si mostra l'id
    }

    [Fact]
    public async Task I_filtri_per_chat_e_per_stato_si_combinano()
    {
        await InsertAsync(NewChat(Group), NewChat(OtherGroup));
        await InsertAsync(Rem(Group, "g-attesa"), Rem(Group, "g-inviato", status: ReminderStatus.Sent), Rem(OtherGroup, "o-attesa"));
        var admin = NewReminderAdmin();

        Assert.Equal(["g-attesa", "g-inviato"], (await admin.ListAsync(Group, null, 0, TestContext.Current.CancellationToken)).Rows.Select(r => r.Reminder.Text).Order());
        Assert.Equal(["g-attesa", "o-attesa"], (await admin.ListAsync(null, ReminderStatus.Pending, 0, TestContext.Current.CancellationToken)).Rows.Select(r => r.Reminder.Text).Order());
        Assert.Equal(["g-attesa"], (await admin.ListAsync(Group, ReminderStatus.Pending, 0, TestContext.Current.CancellationToken)).Rows.Select(r => r.Reminder.Text));
        Assert.Empty((await admin.ListAsync(OtherGroup, ReminderStatus.Failed, 0, TestContext.Current.CancellationToken)).Rows);
    }

    [Fact]
    public async Task L_elenco_si_divide_in_pagine_senza_perdere_ne_ripetere_nessuno()
    {
        await InsertAsync(NewChat(Group));
        await InsertAsync(Enumerable.Range(1, ReminderAdmin.PageSize + 5).Select(i => (object)Rem(Group, $"r{i:D3}", remindAt: 1_000 + i)).ToArray());
        var admin = NewReminderAdmin();

        var first = await admin.ListAsync(null, null, 0, TestContext.Current.CancellationToken);
        var second = await admin.ListAsync(null, null, 1, TestContext.Current.CancellationToken);

        Assert.Equal(ReminderAdmin.PageSize + 5, first.Total);
        Assert.Equal((ReminderAdmin.PageSize, 5), (first.Rows.Count, second.Rows.Count));
        Assert.Equal(ReminderAdmin.PageSize + 5, first.Rows.Concat(second.Rows).Select(r => r.Reminder.Id).Distinct().Count());
        Assert.Empty((await admin.ListAsync(null, null, 5, TestContext.Current.CancellationToken)).Rows); // una pagina oltre la fine è vuota, non un errore
    }

    [Fact]
    public async Task I_conteggi_per_stato_valgono_per_tutte_le_chat_o_per_una()
    {
        await InsertAsync(NewChat(Group), NewChat(OtherGroup));
        await InsertAsync(Rem(Group), Rem(Group), Rem(Group, status: ReminderStatus.Sent), Rem(OtherGroup, status: ReminderStatus.Failed), Rem(OtherGroup, status: ReminderStatus.Cancelled));
        var admin = NewReminderAdmin();

        Assert.Equal(new ReminderCounts(5, 2, 1, 1, 1), await admin.CountsAsync(null, TestContext.Current.CancellationToken));
        Assert.Equal(new ReminderCounts(3, 2, 1, 0, 0), await admin.CountsAsync(Group, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Si_annulla_solo_un_promemoria_in_attesa()
    {
        await InsertAsync(NewChat(Group));
        await InsertAsync(Rem(Group, "in attesa"), Rem(Group, "inviato", status: ReminderStatus.Sent));
        var admin = NewReminderAdmin();
        await using var db = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        var pending = await db.Reminders.SingleAsync(r => r.Text == "in attesa", TestContext.Current.CancellationToken);
        var sent = await db.Reminders.SingleAsync(r => r.Text == "inviato", TestContext.Current.CancellationToken);

        Assert.True((await admin.CancelAsync(pending.Id, TestContext.Current.CancellationToken)).Ok);
        Assert.False((await admin.CancelAsync(pending.Id, TestContext.Current.CancellationToken)).Ok); // già annullato
        Assert.False((await admin.CancelAsync(sent.Id, TestContext.Current.CancellationToken)).Ok);   // già partito: non si tocca
        Assert.False((await admin.CancelAsync(99_999, TestContext.Current.CancellationToken)).Ok);     // non esiste

        await using var check = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);
        Assert.Equal([ReminderStatus.Cancelled, ReminderStatus.Sent], await check.Reminders.Select(r => r.Status).OrderBy(s => s).ToListAsync(TestContext.Current.CancellationToken));
    }

    // =====================================================================================================================================
    // StatsService: i numeri della Home
    // =====================================================================================================================================

    // un momento «alle HH:mm di Roma» del giorno dato, in secondi Unix
    private static long RomeAt(DateOnly day, int hour, int minute = 0) =>
        new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, minute)), RomeTime.Zone.GetUtcOffset(day.ToDateTime(new TimeOnly(hour, minute)))).ToUnixTimeSeconds();

    private static readonly DateOnly Today = new(2026, 12, 17);
    private StatsService NewStats() => new(_dbFactory, new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero))); // le 11:00 a Roma

    [Fact]
    public async Task I_giorni_si_contano_a_Roma_e_i_promemoria_non_sono_risposte()
    {
        await InsertAsync(NewChat(Group, "Cena"));
        await InsertAsync(
            Msg(Group, "r-oggi-mezzanotte", RomeAt(Today, 0, 5)),                       // appena dopo la mezzanotte di Roma: è di oggi (in UTC sarebbe ieri)
            Msg(Group, "r-ieri-sera", RomeAt(Today.AddDays(-1), 23, 55)),               // un attimo prima: è di ieri
            Msg(Group, "r-6-giorni-fa", RomeAt(Today.AddDays(-6), 0, 10)),              // ancora dentro i 7 giorni
            Msg(Group, "r-7-giorni-fa", RomeAt(Today.AddDays(-7), 23, 50)),             // fuori dai 7 giorni, dentro il grafico
            Msg(Group, "r-vecchio", RomeAt(Today.AddDays(-30), 12)),                    // solo nel totale
            Msg(Group, "b-risposta-oggi", RomeAt(Today, 9), fromBot: true, body: "una risposta"),
            Msg(Group, "b-promemoria-oggi", RomeAt(Today, 9, 30), fromBot: true, body: ReminderService.MessagePrefix + " cena"));

        var stats = await NewStats().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal((5, 1, 3), (stats.Received, stats.ReceivedToday, stats.ReceivedWeek)); // oggi, ieri, 6 giorni fa = 3 nella settimana
        Assert.Equal((1, 1, 1), (stats.Answers, stats.AnswersToday, stats.AnswersWeek));     // il promemoria inviato non conta come risposta
    }

    [Fact]
    public async Task Il_grafico_ha_14_giorni_con_oggi_per_ultimo_e_ogni_messaggio_nel_suo_giorno()
    {
        await InsertAsync(NewChat(Group));
        await InsertAsync(
            Msg(Group, "oggi1", RomeAt(Today, 8)), Msg(Group, "oggi2", RomeAt(Today, 10)), Msg(Group, "ieri", RomeAt(Today.AddDays(-1), 23, 59)),
            Msg(Group, "primo-giorno", RomeAt(Today.AddDays(-13), 0, 1)), Msg(Group, "fuori", RomeAt(Today.AddDays(-14), 23, 59)),
            Msg(Group, "risp", RomeAt(Today, 8, 1), fromBot: true));

        var days = (await NewStats().GetAsync(TestContext.Current.CancellationToken)).Days;

        Assert.Equal(StatsService.ChartDays, days.Count);
        Assert.Equal((Today.AddDays(-13), Today), (days[0].Day, days[^1].Day));
        Assert.Equal((2, 1), (days[^1].Received, days[^1].Answers));
        Assert.Equal(1, days[^2].Received);
        Assert.Equal(1, days[0].Received);
        Assert.Equal(4, days.Sum(d => d.Received)); // il primo giorno (1) + ieri (1) + oggi (2); quello di 14 giorni fa è fuori dal grafico
    }

    [Fact]
    public async Task Le_chat_piu_attive_sono_al_massimo_cinque_in_ordine_e_contano_solo_la_settimana()
    {
        var chats = Enumerable.Range(1, 6).Select(i => NewChat($"12036300000000010{i}@g.us", $"Chat{i}")).ToArray();
        await InsertAsync(chats.Cast<object>().ToArray());
        var id = 0;
        foreach (var (chat, count) in chats.Zip(new[] { 1, 6, 3, 5, 2, 4 })) // la chat 1 ha 1 messaggio, la chat 2 ne ha 6...
            await InsertAsync(Enumerable.Range(0, count).Select(_ => (object)Msg(chat.ChatId, $"m{++id}", RomeAt(Today, 8))).ToArray());
        await InsertAsync(Enumerable.Range(0, 20).Select(_ => (object)Msg(chats[0].ChatId, $"vecchio{++id}", RomeAt(Today.AddDays(-20), 8))).ToArray()); // vecchi: non contano

        var top = (await NewStats().GetAsync(TestContext.Current.CancellationToken)).TopChats;

        Assert.Equal(["Chat2", "Chat4", "Chat6", "Chat3", "Chat5"], top.Select(t => t.Chat.Name)); // la «Chat1» è sesta anche se in totale ha più messaggi
        Assert.Equal([6, 5, 4, 3, 2], top.Select(t => t.Messages));
    }

    [Fact]
    public async Task Chat_e_promemoria_per_stato_sono_nei_numeri_della_Home()
    {
        await InsertAsync(NewChat(Group), NewChat(OtherGroup), NewChat(Contact));
        await InsertAsync(Rem(Group), Rem(Group, status: ReminderStatus.Sent), Rem(Group, status: ReminderStatus.Sent), Rem(OtherGroup, status: ReminderStatus.Failed));

        var stats = await NewStats().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal((3, 2, 1), (stats.Chats, stats.Groups, stats.Privates));
        Assert.Equal(new ReminderCounts(4, 1, 2, 1, 0), stats.Reminders);
        Assert.Equal(2, stats.SentReminders);
    }

    [Fact]
    public async Task Senza_nessun_dato_i_numeri_sono_zero_e_il_grafico_c_e_comunque()
    {
        var stats = await NewStats().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal((0, 0, 0, 0), (stats.Chats, stats.Received, stats.Answers, stats.Reminders.Total));
        Assert.Equal(StatsService.ChartDays, stats.Days.Count);
        Assert.Empty(stats.TopChats);
    }

    // =====================================================================================================================================
    // Il passaggio da un database della fase 5 (senza la tabella delle impostazioni e con la chiave esterna dei messaggi)
    // =====================================================================================================================================

    [Fact]
    public async Task Un_database_della_fase_5_si_aggiorna_senza_perdere_niente_e_i_messaggi_sopravvivono_alla_chat()
    {
        // 1. un database «della fase 5»: migrazioni fino ai promemoria, con una chat, un messaggio e un promemoria
        await using (var old = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            await old.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
        }
        await using (var old = await _dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            await old.GetService<IMigrator>().MigrateAsync("20261214213201_AddReminders", TestContext.Current.CancellationToken);
            await old.Database.ExecuteSqlRawAsync(
                "INSERT INTO chats (ChatId, Kind, ReplyMode, BotName, SystemPrompt, ErrorReply, ReminderLeadMinutes) VALUES ('120363000000000001@g.us', 'group', 'name', 'Eren', 'prompt', 'errore', 30)", TestContext.Current.CancellationToken);
            await old.Database.ExecuteSqlRawAsync(
                "INSERT INTO messages (MessageId, ChatId, Body, Timestamp, FromBot) VALUES ('m1', '120363000000000001@g.us', 'ciao', 1780000000, 0)", TestContext.Current.CancellationToken);
            await old.Database.ExecuteSqlRawAsync(
                "INSERT INTO reminders (ChatId, Text, EventAt, RemindAt, Status) VALUES ('120363000000000001@g.us', 'cena', 2000001800, 2000000000, 'pending')", TestContext.Current.CancellationToken);
        }

        // 2. l'avvio del server nuovo applica le migrazioni mancanti (impostazioni + niente più chiave esterna sui messaggi)
        await ErenDb.MigrateAsync(_dbFactory);

        // 3. i dati ci sono ancora, la tabella delle impostazioni c'è ed è vuota
        Assert.Equal((1, 1, 1, 0), (await CountAsync<Chat>(), await CountAsync<Message>(), await CountAsync<Reminder>(), await CountAsync<Setting>()));

        // 4. togliere la chat tenendo i messaggi li lascia nel database (prima la chiave esterna lo impediva)
        var result = await NewChatAdmin().RemoveAsync("120363000000000001@g.us", deleteMessages: false, TestContext.Current.CancellationToken);
        Assert.True(result.Ok);
        Assert.Equal((0, 1, 0), (await CountAsync<Chat>(), await CountAsync<Message>(), await CountAsync<Reminder>()));
    }
}

/// <summary>Il bridge finto per GET /chat-info: risponde con nome e foto decisi dal test, oppure è «spento» (Down). Conta le richieste.</summary>
public sealed class FakeChatInfoHandler : HttpMessageHandler
{
    private int _requests;
    public int Requests => Volatile.Read(ref _requests);
    public bool Down { get; set; }
    public string? Name { get; set; }
    public byte[]? Picture { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        Interlocked.Increment(ref _requests);
        if (Down)
            throw new HttpRequestException("bridge spento (finto)");
        var body = System.Text.Json.JsonSerializer.Serialize(new { ok = true, name = Name, picture = Picture is null ? null : Convert.ToBase64String(Picture) });
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }
}
