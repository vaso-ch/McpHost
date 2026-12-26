using System.Collections.Immutable;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed class TelegramBotConfigurationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "McpHost-BotConfig-" + Guid.NewGuid().ToString("N"));
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static TelegramBotSettings ValidBot() => new()
    {
        OwnerUserIds = [123], NotifyChatId = -456,
        DefaultTalkTarget = "test-agent", RelayAgentId = "test-agent", DecisionHandlerAgentId = "test-agent",
        Agents = [new() { Id = "test-agent", Name = "Test Agent", Aliases = ["helper", "помощник"] }],
        Projects = [new() { Name = "SampleApp", CwdPrefixes = [@"C:\Projects\Sampleapp"], TmuxSession = "test-sample" },
            new() { Name = "ExampleProject", CwdPrefixes = [@"C:\Projects\ExampleProject"], TmuxSession = "test-example" }]
    };

    [Fact]
    public async Task Bot_enable_requires_chat_and_routes_then_survives_restart()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        var incomplete = ValidBot() with { TokenSlot = "grok", NotifyChatId = 0, DefaultTalkTarget = "", RelayAgentId = "", DecisionHandlerAgentId = "" };
        editor.Configuration = editor.Configuration with { TelegramBot = incomplete };
        Assert.True(editor.Save().Success);
        editor.Configuration = editor.Configuration with { Modules = editor.Configuration.Modules with { TelegramBot = true } };
        Assert.Contains("notifyChatId", editor.TelegramBotValidationError);
        Assert.False(editor.Save().Success);
        Assert.False(new SettingsStore(_directory).Load().Settings!.Configuration.Modules.TelegramBot);
        editor.Configuration = editor.Configuration with { TelegramBot = incomplete with { NotifyChatId = 123 } };
        Assert.Contains("defaultTalkTarget", editor.TelegramBotValidationError);
        Assert.False(editor.Save().Success);
        editor.Configuration = editor.Configuration with { TelegramBot = ValidBot() with { TokenSlot = "grok", NotifyChatId = 123 } };
        Assert.True(editor.EnsureTelegramBotRunnerProfile(out _));
        Assert.True(editor.Save().Success);
        var restart = new SettingsService(new SettingsStore(_directory));
        Assert.True(restart.Reload().Success);
        Assert.True(restart.Current.Configuration.Modules.TelegramBot);
        Assert.False(restart.Current.Configuration.Modules.WriteEnabled);
        Assert.Equal(123, restart.Current.Configuration.TelegramBot.NotifyChatId);
        Assert.Null(new SettingsEditor(restart).TelegramBotValidationError);

        var tokens = new TelegramBotTokenStore(Path.Combine(_directory, "tokens"));
        tokens.Save("grok", "123:" + Guid.NewGuid().ToString("N"));
        var manager = new TelegramBotManager(tokens, new TelegramApiGate(),
            tokenSlot: () => restart.Current.Configuration.TelegramBot.TokenSlot);
        // Initialize the module registry offline, with no external update receiver.
        await using var module = new TelegramBotModule(manager, () => restart.Current.Configuration);
        await using var registry = new ModuleRegistry(restart, [new(module, flags => flags.TelegramBot)]);
        await registry.InitializeAsync();
        Assert.Equal(ModuleState.Ready, Assert.Single(registry.GetStatus()).State);
        Assert.Null(manager.LastSuccessAt);
    }

    [Fact]
    public void Named_profiles_survive_renaming_without_changing_delivery_or_sharing_one_client()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.Client, "work", "telegram_user:read"));
        Assert.True(editor.AddKey(KeyRole.Client, "plans", "telegram_user:read"));
        var first = new TelegramWatchReceiver("work", "one") { IncludeText = true };
        var second = new TelegramWatchReceiver("plans", "two") { DisplayName = "Календарь" };
        editor.Configuration = editor.Configuration with { TelegramWatchReceivers = [first, second] };
        Assert.True(editor.Save().Success);
        var renamed = first with { DisplayName = "Проект" };
        Assert.Equal(first.Revision, renamed.Revision);
        editor.Configuration = editor.Configuration with { TelegramWatchReceivers = [renamed, second] };
        Assert.True(editor.Save().Success);
        editor.Configuration = editor.Configuration with { TelegramWatchReceivers = [renamed, second with { ClientId = "work" }] };
        Assert.False(editor.Save().Success);
        editor.Configuration = editor.Configuration with { TelegramWatchReceivers = [renamed with { DisplayName = new string('a', 81) }] };
        Assert.False(editor.Save().Success);
        var reloaded = new SettingsStore(_directory).Load().Settings!;
        Assert.Equal(renamed, reloaded.Configuration.TelegramWatchReceivers[0]);
        Assert.Equal(second, reloaded.Configuration.TelegramWatchReceivers[1]);
        Assert.All(reloaded.Keys, key => Assert.Equal(new KeyScope("telegram_user", Operation.Read), Assert.Single(key.Scopes)));
    }

    [Fact]
    public void Legacy_settings_without_bot_section_load_defaults_even_when_flag_is_enabled()
    {
        Assert.True(new SettingsStore(_directory).Load().Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"),
            """{"version":1,"configuration":{"modules":{"telegramBot":true}},"keys":[]}""");
        var result = new SettingsStore(_directory).Load();
        Assert.True(result.Success, result.Error.ToString());
        var bot = result.Settings!.Configuration.TelegramBot;
        Assert.Equal("hermes", bot.TokenSlot);
        Assert.Empty(bot.WebhookSenderName);
        Assert.Empty(bot.OwnerUserIds);
        Assert.Empty(bot.Agents);
        Assert.Empty(bot.Projects);
        Assert.Equal(20, bot.RateLimitPerMinute);
        Assert.Equal(180, bot.HistoryRetentionDays);
        Assert.Equal(72, bot.DecisionTtlHours);
        Assert.NotNull(SettingsValidation.TelegramBotError(bot, true));
    }

    [Fact]
    public void Editor_round_trip_preserves_every_bot_field_and_uses_notify_chat_by_default()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        var bot = ValidBot() with { TokenSlot = "grok", WebhookSenderName = "Example", CommandChatIds = [-789, 321],
            RateLimitPerMinute = 42, HistoryRetentionDays = 90, DecisionTtlHours = 48 };
        editor.Configuration = editor.Configuration with { TelegramBot = bot, Modules = new() { TelegramBot = true } };
        Assert.Null(editor.TelegramBotValidationError);
        Assert.True(editor.Save().Success);
        var loaded = new SettingsStore(_directory).Load();
        Assert.True(loaded.Success);
        Assert.Equal(JsonSerializer.Serialize(bot, Json), JsonSerializer.Serialize(loaded.Settings!.Configuration.TelegramBot, Json));
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "settings.json")));
        var json = saved.RootElement.GetProperty("configuration").GetProperty("telegramBot");
        Assert.Equal("grok", json.GetProperty("tokenSlot").GetString());
        Assert.False(json.TryGetProperty("effectiveCommandChatIds", out _));
        Assert.Equal(new long[] { -456 }, ValidBot().EffectiveCommandChatIds.ToArray());
        Assert.Equal(new long[] { -789, 321 }, bot.EffectiveCommandChatIds.ToArray());
    }

    public static IEnumerable<object[]> InvalidPolicies()
    {
        var bot = ValidBot();
        yield return [bot with { TokenSlot = "other" }, "tokenSlot"];
        yield return [bot with { OwnerUserIds = [] }, "ownerUserIds"];
        yield return [bot with { OwnerUserIds = default }, "ownerUserIds"];
        yield return [bot with { OwnerUserIds = [-1] }, "ownerUserIds"];
        yield return [bot with { OwnerUserIds = [1, 1] }, "ownerUserIds"];
        yield return [bot with { NotifyChatId = 0 }, "notifyChatId"];
        yield return [bot with { CommandChatIds = [0] }, "commandChatIds"];
        yield return [bot with { CommandChatIds = [1, 1] }, "commandChatIds"];
        yield return [bot with { CommandChatIds = default }, "commandChatIds"];
        yield return [bot with { RateLimitPerMinute = 0 }, "Лимит"];
        yield return [bot with { HistoryRetentionDays = -1 }, "Лимит"];
        yield return [bot with { DecisionTtlHours = 0 }, "Лимит"];
        yield return [bot with { Agents = default }, "массивами"];
        yield return [bot with { Projects = default }, "массивами"];
        yield return [bot with { Agents = [bot.Agents[0], bot.Agents[0] with { Id = "TEST-AGENT" }] }, "ID"];
        yield return [bot with { Agents = [bot.Agents[0] with { Id = "bad id" }] }, "ID"];
        yield return [bot with { Agents = [bot.Agents[0] with { Name = "" }] }, "имя"];
        yield return [bot with { Agents = [bot.Agents[0] with { Aliases = default }] }, "aliases"];
        yield return [bot with { Agents = [bot.Agents[0] with { Aliases = ["helper", "HELPER"] }] }, "алиасы"];
        yield return [bot with { Agents = [bot.Agents[0], new() { Id = "other", Name = "Other", Aliases = ["HELPER"] }] }, "алиасы"];
        yield return [bot with { Agents = [bot.Agents[0] with { Aliases = [""] }] }, "алиасы"];
        yield return [bot with { DefaultTalkTarget = "missing" }, "defaultTalkTarget"];
        yield return [bot with { RelayAgentId = "missing" }, "relayAgentId"];
        yield return [bot with { DecisionHandlerAgentId = "missing" }, "decisionHandlerAgentId"];
        yield return [bot with { DefaultTalkTarget = "" }, "defaultTalkTarget"];
        yield return [bot with { Projects = [bot.Projects[0], bot.Projects[0] with { Name = "SAMPLEAPP" }] }, "projects"];
        yield return [bot with { Projects = [bot.Projects[0] with { CwdPrefixes = [] }] }, "projects"];
        yield return [bot with { GuestUserIds = bot.OwnerUserIds }, "guestUserIds"];
        yield return [bot with { GuestUserIds = [4,4] }, "guestUserIds"];
        yield return [bot with { Projects = [bot.Projects[0] with { CwdPrefixes = [""] }] }, "projects"];
    }

    [Theory]
    [MemberData(nameof(InvalidPolicies))]
    public void Invalid_policies_have_actionable_errors_and_cannot_be_saved(TelegramBotSettings bot, string field)
    {
        var service = new SettingsService(new SettingsStore(_directory));
        var reload = service.Reload();
        Assert.True(reload.Success, reload.Error.ToString());
        var editor = new SettingsEditor(service);
        editor.Configuration = editor.Configuration with { TelegramBot = bot, Modules = new() { TelegramBot = true } };
        Assert.Contains(field, editor.TelegramBotValidationError!);
        Assert.Equal(SettingsError.InvalidConfiguration, editor.Save().Error);
        Assert.False(service.Current.Configuration.Modules.TelegramBot);
        Assert.False(File.Exists(Path.Combine(_directory, "settings.json")));
    }

    [Fact]
    public void Disabled_module_can_have_empty_defaults_but_not_broken_references()
    {
        Assert.Null(SettingsValidation.TelegramBotError(new(), false));
        Assert.NotNull(SettingsValidation.TelegramBotError(new() { DefaultTalkTarget = "missing" }, false));
        Assert.NotNull(SettingsValidation.TelegramBotError(null, false));
    }

    [Theory]
    [InlineData(@"c:/PROJECTS/sampleapp/src", "SampleApp")]
    [InlineData(@"C:\PROJECTS\EXAMPLEPROJECT\", "ExampleProject")]
    [InlineData(@"c:/projects/ExampleProject/tests\unit", "ExampleProject")]
    [InlineData(@"C:\Projects\ExampleProjectSibling", null)]
    [InlineData(@"C:\elsewhere", null)]
    [InlineData(null, null)]
    public void Project_lookup_ignores_case_and_slash_style_with_directory_boundaries(string? cwd, string? name)
        => Assert.Equal(name, ValidBot().FindProjectByCwd(cwd)?.Name);

    [Fact]
    public void Project_lookup_prefers_longest_matching_prefix()
    {
        var bot = ValidBot();
        bot = bot with { Projects = bot.Projects.Add(new() { Name = "Nested", CwdPrefixes = ["c:/PROJECTS/exampleproject/sub/"], TmuxSession = "test-nested" }) };
        Assert.Equal("Nested", bot.FindProjectByCwd(@"C:\Projects\ExampleProject\sub\folder")?.Name);
    }

    [Fact]
    public async Task Invalid_bot_configuration_keeps_host_and_other_modules_available_without_network_calls()
    {
        Assert.True(new SettingsStore(_directory).Load().Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"),
            """{"version":1,"configuration":{"modules":{"telegramBot":true,"demo":true},"telegramBot":{"tokenSlot":"invalid","ownerUserIds":[]}},"keys":[]}""");
        var service = new SettingsService(new SettingsStore(_directory));
        var loaded = service.Reload();
        Assert.True(loaded.Success, loaded.Error.ToString());
        var bot = new TelegramBotManager(new TelegramBotTokenStore(Path.Combine(_directory, "tokens")), new TelegramApiGate());
        await using var module = new TelegramBotModule(bot, () => service.Current.Configuration);
        await using var registry = new ModuleRegistry(service,
            [new(module, flags => flags.TelegramBot), new(new DemoReadModule(), flags => flags.Demo)]);
        await registry.InitializeAsync();
        Assert.Equal(ModuleState.NeedsConfig, registry.GetStatus().Single(s => s.ModuleId == "telegram_bot").State);
        Assert.Equal(ModuleState.Ready, registry.GetStatus().Single(s => s.ModuleId == "demo").State);
        Assert.Null(bot.LastSuccessAt);
        Assert.Equal(TelegramApiError.None, bot.LastError);
        var context = new ModuleExecutionContext("client", "test", DateTimeOffset.UtcNow.AddSeconds(5), default, 1,
            CallerRole.Client, [], new(50, 100, 1048576));
        var status = await module.ExecuteAsync(TelegramBotModule.GetStatusTool, JsonSerializer.SerializeToElement(new { }), context);
        Assert.Equal("needs_config", status.Data!.Value.GetProperty("state").GetString());
        Assert.Equal(ToolErrorCode.MODULE_UNAVAILABLE,
            (await module.ExecuteAsync(TelegramBotModule.GetMeTool, JsonSerializer.SerializeToElement(new { }), context)).Error!.Code);
        var editor = new SettingsEditor(service);
        editor.Configuration = editor.Configuration with { TelegramBot = ValidBot() };
        Assert.True(editor.EnsureTelegramBotRunnerProfile(out var created));
        Assert.True(created);
        Assert.True(editor.Save().Success);
        await registry.RefreshAsync();
        Assert.Equal(ModuleState.NeedsAuth, registry.GetStatus().Single(s => s.ModuleId == "telegram_bot").State);
    }

    [Fact]
    public void Bot_profiles_validate_individually_and_preserve_links_through_rotation_and_deletion()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.Client, "same", "telegram_bot:read"));
        Assert.True(editor.AddKey(KeyRole.Client, "same", "telegram_bot:read"));
        var first = editor.Keys[^2].KeyId;
        var second = editor.Keys[^1].KeyId;
        var original = ValidBot();
        var a = original.Profiles.Single() with { KeyIds = [first] };
        var b = a with { TokenSlot = "bot-" + Guid.NewGuid().ToString("N"), Name = "second", KeyIds = [second] };
        var multiple = original with { Bots = [a, b] };
        Assert.Null(SettingsValidation.TelegramBotError(multiple, true));
        Assert.Null(multiple.SlotForKey("other"));
        Assert.NotNull(SettingsValidation.TelegramBotError(multiple with { Bots = [] }, true));
        Assert.Null(SettingsValidation.TelegramBotError(multiple with { Bots = [] }, false));
        foreach (var broken in new[] { b with { TokenSlot = "../escape" }, b with { TokenSlot = a.TokenSlot },
            b with { Name = a.Name.ToUpperInvariant() }, b with { KeyIds = [first] },
            b with { RelayAgentId = "unknown" }, b with { DecisionHandlerAgentId = "" }, b with { DefaultTalkTarget = "" } })
            Assert.NotNull(SettingsValidation.TelegramBotError(multiple with { Bots = [a, broken] }, true));
        editor.Configuration = editor.Configuration with
        {
            Modules = editor.Configuration.Modules with { TelegramBot = true },
            TelegramBot = multiple
        };
        Assert.True(editor.Save().Success);
        Assert.True(editor.Rotate(first));
        var next = editor.Keys[^1].KeyId;
        Assert.True(editor.Save().Success);
        Assert.True(service.Reload().Success);
        var config = service.Desired.Configuration;
        Assert.True(config.Modules.TelegramBot);
        Assert.Null(config.TelegramBot.SlotForKey(first));
        Assert.Equal(a.TokenSlot, config.TelegramBot.SlotForKey(next));
        Assert.Equal(b.TokenSlot, config.TelegramBot.SlotForKey(second));
        Assert.True(service.Rotate(second, TimeSpan.FromMinutes(2), out var replacement).Success);
        Assert.Equal(b.TokenSlot, service.Current.Configuration.TelegramBot.SlotForKey(replacement!.KeyId));
        Assert.Equal(b.TokenSlot, service.Current.Configuration.TelegramBot.SlotForKey(second));
        editor.Reset();
        Assert.True(editor.DeleteConnection(next));
        Assert.True(editor.Save().Success);
        Assert.Null(service.Current.Configuration.TelegramBot.SlotForKey(next));
        Assert.Equal(b.TokenSlot, service.Current.Configuration.TelegramBot.SlotForKey(replacement.KeyId));
    }

    [Fact]
    public void Bot_token_slots_allow_recovery_and_detect_a_second_token_for_the_same_bot()
    {
        var tokens = new TelegramBotTokenStore(_directory);
        var slot = "bot-" + Guid.NewGuid().ToString("N");
        tokens.Save(slot, "987:" + Guid.NewGuid().ToString("N"));
        Assert.True(tokens.SameBot(slot, "987:" + Guid.NewGuid().ToString("N")));
        Assert.False(tokens.SameBot(slot, "9876:" + Guid.NewGuid().ToString("N")));
        Assert.Equal(slot, Assert.Single(tokens.SavedSlots()));
        Assert.Throws<ArgumentException>(() => tokens.HasToken("bot-../escape"));
        tokens.Clear(slot);
        Assert.Empty(tokens.SavedSlots());
    }

    [Fact]
    public void Enabling_multiple_bots_without_any_read_keys_creates_separate_read_only_profiles_once()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        var original = ValidBot();
        var a = original.Profiles.Single();
        var b = a with { Name = "second", TokenSlot = "grok" };
        editor.Configuration = editor.Configuration with
        {
            Modules = editor.Configuration.Modules with { TelegramBot = true },
            TelegramBot = original with { Bots = [a, b] }
        };
        Assert.True(editor.EnsureNewModuleProfiles());
        Assert.True(editor.Save().Success);
        var profiles = service.Desired.Configuration.TelegramBot.Profiles;
        var ids = profiles.Select(p => Assert.Single(p.KeyIds)).ToArray();
        Assert.NotEqual(ids[0], ids[1]);
        Assert.All(ids, id => Assert.Equal("telegram_bot:read", editor.Keys.Single(k => k.KeyId == id).Scopes));
        Assert.True(editor.DeleteConnection(ids[0]));
        Assert.True(editor.EnsureNewModuleProfiles());
        Assert.True(editor.Save().Success);
        Assert.Empty(service.Desired.Configuration.TelegramBot.Profiles[0].KeyIds);
    }

    [Fact]
    public void Saving_bot_enable_with_two_keys_one_client_and_a_renamed_watch_survives_restart()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.Client, "same-client", "telegram_user:read"));
        Assert.True(editor.AddKey(KeyRole.Client, "same-client", "demo:read"));
        var a = editor.Keys[^2];
        var b = editor.Keys[^1];
        var legacy = new TelegramWatchReceiver(a.ClientId, "one") { IncludeText = true, DisplayName = "Original" };
        var bot = ValidBot();
        editor.Configuration = editor.Configuration with
        {
            TelegramBot = bot with { NotifyChatId = 0, RelayAgentId = "", DecisionHandlerAgentId = "", DefaultTalkTarget = "" },
            TelegramWatchReceivers = [legacy], TelegramDialogCatalogClients = [a.ClientId]
        };
        Assert.True(editor.Save().Success);
        Assert.False(editor.SetTelegramCatalog(b.KeyId, true));
        Assert.True(editor.SetTelegramRead(b.KeyId, true));
        Assert.Null(editor.Configuration.WatchReceiver(b.ClientId, b.KeyId));
        Assert.DoesNotContain(b.KeyId, editor.Configuration.TelegramDialogCatalogKeyIds);
        Assert.True(editor.SetTelegramCatalog(b.KeyId, true));
        Assert.True(editor.SetTelegramCatalog(b.KeyId, false));
        Assert.True(editor.SetTelegramReceiver(b.KeyId, new(b.ClientId, "two") { DisplayName = "Second" }));
        var settings = editor.Configuration;
        Assert.Equal("one", settings.WatchReceiver(a.ClientId, a.KeyId)!.AgentId);
        Assert.True(settings.WatchReceiver(a.ClientId, a.KeyId)!.IncludeText);
        Assert.False(settings.WatchReceiver(b.ClientId, b.KeyId)!.IncludeText);
        Assert.Null(settings.WatchReceiver(b.ClientId, "unrelated"));
        Assert.True(editor.SetTelegramReceiver(a.KeyId, settings.WatchReceiver(a.ClientId, a.KeyId)! with { DisplayName = "Updated" }));
        editor.Configuration = editor.Configuration with
        {
            Modules = editor.Configuration.Modules with { TelegramBot = true, TelegramUser = true },
            TelegramBot = bot with { Bots = [bot.Profiles.Single()] }
        };
        Assert.True(editor.EnsureNewModuleProfiles());
        Assert.True(editor.Save().Success);
        var restart = new SettingsService(new SettingsStore(_directory));
        Assert.True(restart.Reload().Success);
        var saved = restart.Desired.Configuration;
        Assert.True(saved.Modules.TelegramBot);
        Assert.Equal(bot.NotifyChatId, saved.TelegramBot.NotifyChatId);
        Assert.Equal("Updated", saved.WatchReceiver(a.ClientId, a.KeyId)!.DisplayName);
        Assert.Equal("Second", saved.WatchReceiver(b.ClientId, b.KeyId)!.DisplayName);
        Assert.Equal(a.KeyId, Assert.Single(saved.TelegramDialogCatalogKeyIds));
        Assert.Empty(saved.TelegramDialogCatalogClients);
        Assert.Contains("demo:read", editor.Keys.Single(k => k.KeyId == b.KeyId).Scopes);
        Assert.DoesNotContain(":write", editor.Keys.Single(k => k.KeyId == b.KeyId).Scopes);
        var changed = new SettingsEditor(restart);
        Assert.True(changed.Rotate(a.KeyId));
        var replacement = changed.Keys[^1];
        Assert.True(changed.Save().Success);
        Assert.Equal(replacement.KeyId, Assert.Single(restart.Desired.Configuration.TelegramDialogCatalogKeyIds));
        Assert.Equal("Updated", restart.Desired.Configuration.WatchReceiver(a.ClientId, replacement.KeyId)!.DisplayName);
        Assert.Null(restart.Desired.Configuration.WatchReceiver(a.ClientId, a.KeyId));
        Assert.True(changed.SetTelegramReceiver(b.KeyId, null));
        Assert.True(changed.Save().Success);
        Assert.Single(restart.Desired.Configuration.TelegramWatchReceivers);
    }

    [Fact]
    public void Adding_another_reader_after_legacy_setup_does_not_copy_the_saved_catalog_or_recipient()
    {
        var service = new SettingsService(new SettingsStore(_directory));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.Client, "shared", "telegram_user:read"));
        var first = editor.Keys[^1];
        editor.Configuration = editor.Configuration with
        {
            TelegramDialogCatalogClients = ["shared"],
            TelegramWatchReceivers = [new("shared", "agent") { IncludeText = true }]
        };
        Assert.True(editor.Save().Success);
        Assert.True(editor.AddKey(KeyRole.Client, "shared", "telegram_user:read"));
        var second = editor.Keys[^1];
        Assert.True(editor.Save().Success);
        Assert.True(service.Reload().Success);
        var config = service.Desired.Configuration;
        Assert.True(config.WatchReceiver("shared", first.KeyId)!.IncludeText);
        Assert.Null(config.WatchReceiver("shared", second.KeyId));
        Assert.Equal(first.KeyId, Assert.Single(config.TelegramDialogCatalogKeyIds));
        Assert.Empty(config.TelegramDialogCatalogClients);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
