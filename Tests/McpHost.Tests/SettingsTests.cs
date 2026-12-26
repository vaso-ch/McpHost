using System.Diagnostics;
using System.Collections.Immutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed class SettingsTests : IDisposable
{
    private const string Marker = "SYNTH_SECRET_MARKER_P1B_only_for_tests_0123456789";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "McpHost-P1B-" + Guid.NewGuid().ToString("N"));
    private SettingsStore Store(ISecretProtector? protector = null) => new(_directory, protector);
    private SettingsService Service(TimeProvider? clock = null)
    {
        var service = new SettingsService(Store(), clock);
        Assert.True(service.Reload().Success);
        return service;
    }
    private static ApiKey AppKey() => SettingsService.GenerateKey(KeyRole.SharedApplication,
        scopes: [new("telegramUser", Operation.Read)]);

    [Fact]
    public void Public_template_loads_with_no_keys_or_recipients_and_valid_example_routes()
    {
        Directory.CreateDirectory(_directory);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "settings.template.json"), Path.Combine(_directory, "settings.json"));
        var loaded = Store().Load();
        Assert.True(loaded.Success);
        var settings = loaded.Settings!;
        Assert.Equal(SettingsError.None, SettingsValidation.Validate(settings));
        Assert.Empty(settings.Keys);
        Assert.Equal(new ModuleFlags(), settings.Configuration.Modules);
        var bot = settings.Configuration.TelegramBot;
        Assert.Empty(bot.WebhookSenderName);
        Assert.Empty(bot.OwnerUserIds);
        Assert.Empty(bot.GuestUserIds);
        Assert.Empty(bot.EffectiveCommandChatIds);
        Assert.Equal(0, bot.NotifyChatId);
        Assert.NotNull(bot.Agent(bot.DefaultTalkTarget));
        Assert.NotNull(bot.Agent(bot.RelayAgentId));
        Assert.NotNull(bot.Agent(bot.DecisionHandlerAgentId));
        Assert.Equal("ExampleProject", bot.FindProjectByCwd(@"C:\Projects\Example\src")?.Name);
    }

    [Fact]
    public void Mcp_connection_json_uses_only_an_active_client_key_and_active_port()
    {
        var now = DateTimeOffset.UtcNow;
        var client = SettingsService.GenerateKey(KeyRole.Client, "hermes", [new("demo", Operation.Read)]);
        var oper = SettingsService.GenerateKey(KeyRole.Operator);
        var shared = SettingsService.GenerateKey(KeyRole.SharedApplication);
        var revoked = SettingsService.GenerateKey(KeyRole.Client, "revoked") with { Revoked = true };
        var expired = SettingsService.GenerateKey(KeyRole.Client, "expired") with { ExpiresAt = now.AddSeconds(-1) };
        var settings = new AppSettings { Keys = [client, oper, shared, revoked, expired] };
        Assert.Equal([client], McpConnectionSnippet.ActiveClientKeys(settings, now));
        using var json = JsonDocument.Parse(McpConnectionSnippet.Json(settings, 17842, client, now));
        Assert.Equal("http://127.0.0.1:17842/mcp", json.RootElement.GetProperty("url").GetString());
        Assert.Equal("Bearer " + client.Secret.Reveal(), json.RootElement.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.Json(settings, 17842, oper, now));
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.Json(settings, 17842, shared, now));
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.Json(settings, 17842, revoked, now));
        Assert.DoesNotContain(oper.Secret.Reveal(), json.RootElement.GetRawText());
    }

    [Fact]
    public void Copied_client_bearer_key_is_stable_after_reopening_protected_settings()
    {
        var protector = new MemoryProtector();
        var store = Store(protector);
        var client = SettingsService.GenerateKey(KeyRole.Client, "persistent-client", [new("demo", Operation.Read)]);
        Assert.True(store.Save(new AppSettings { Protection = SecretProtection.DpapiCurrentUser, Keys = [client] }).Success);
        var first = new SettingsService(store);
        Assert.True(first.Reload().Success);
        var firstKey = Assert.Single(McpConnectionSnippet.ActiveClientKeys(first.Current, DateTimeOffset.UtcNow));
        var firstJson = McpConnectionSnippet.Json(first.Current, 17841, firstKey, DateTimeOffset.UtcNow);

        var reopened = new SettingsService(new SettingsStore(_directory, protector));
        Assert.True(reopened.Reload().Success);
        var reopenedKey = Assert.Single(McpConnectionSnippet.ActiveClientKeys(reopened.Current, DateTimeOffset.UtcNow));
        Assert.Equal(client.KeyId, reopenedKey.KeyId);
        Assert.Equal(firstJson, McpConnectionSnippet.Json(reopened.Current, 17841, reopenedKey, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Hermes_mcp_json_uses_the_installed_stdio_shim_and_same_settings_directory()
    {
        var tray = Path.Combine(_directory, "McpHost.Tray", "bin", "Debug", "net10.0-windows");
        var developmentShim = Path.Combine(_directory, "McpHost.StdioShim", "bin", "Debug", "net10.0");
        Directory.CreateDirectory(tray);
        Directory.CreateDirectory(developmentShim);
        File.WriteAllText(Path.Combine(_directory, "McpHost.slnx"), "");
        foreach (var name in new[] { "McpHost.StdioShim.exe", "McpHost.StdioShim.dll", "McpHost.StdioShim.runtimeconfig.json" })
            File.WriteAllText(Path.Combine(developmentShim, name), "");
        Assert.Equal(Path.Combine(developmentShim, "McpHost.StdioShim.exe"), McpConnectionSnippet.DiscoverShim(tray));

        var installedShim = Path.Combine(tray, "shim");
        Directory.CreateDirectory(installedShim);
        foreach (var name in new[] { "McpHost.StdioShim.exe", "McpHost.StdioShim.dll", "McpHost.StdioShim.runtimeconfig.json" })
            File.WriteAllText(Path.Combine(installedShim, name), "");
        var executable = McpConnectionSnippet.DiscoverShim(tray);
        Assert.Equal(Path.Combine(installedShim, "McpHost.StdioShim.exe"), executable);
        using var json = JsonDocument.Parse(McpConnectionSnippet.HermesMcpJson(executable!, _directory));
        var entry = json.RootElement.GetProperty("mcpServers").GetProperty("mcphost");
        Assert.Equal(executable, entry.GetProperty("command").GetString());
        Assert.Equal(["--config-path", _directory], entry.GetProperty("args").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("Authorization", json.RootElement.GetRawText());
    }

    [Fact]
    public void Hermes_mcp_json_selects_an_active_non_operator_profile_without_placing_a_secret_in_json()
    {
        var now = DateTimeOffset.UtcNow;
        var shared = SettingsService.GenerateKey(KeyRole.SharedApplication, scopes: [new("demo", Operation.Read)]);
        var client = SettingsService.GenerateKey(KeyRole.Client, "telegram-reader", [new("telegram_user", Operation.Read)]);
        var oper = SettingsService.GenerateKey(KeyRole.Operator);
        var revoked = SettingsService.GenerateKey(KeyRole.Client, "revoked") with { Revoked = true };
        var expired = SettingsService.GenerateKey(KeyRole.Client, "expired") with { ExpiresAt = now.AddSeconds(-1) };
        var settings = new AppSettings { Keys = [shared, client, oper, revoked, expired] };

        Assert.Equal([shared, client], McpConnectionSnippet.ActiveHermesKeys(settings, now));
        using var json = JsonDocument.Parse(McpConnectionSnippet.HermesMcpJson(
            Path.Combine(_directory, "shim.exe"), _directory, settings, client, now));
        var args = json.RootElement.GetProperty("mcpServers").GetProperty("mcphost")
            .GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(["--config-path", _directory, "--key-id", client.KeyId], args);
        Assert.DoesNotContain(client.Secret.Reveal(), json.RootElement.GetRawText());
        Assert.DoesNotContain(shared.Secret.Reveal(), json.RootElement.GetRawText());
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.HermesMcpJson("shim.exe", _directory, settings, oper, now));
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.HermesMcpJson("shim.exe", _directory, settings, revoked, now));
        Assert.Throws<InvalidOperationException>(() => McpConnectionSnippet.HermesMcpJson("shim.exe", _directory, settings, expired, now));
    }

    [Fact]
    public void Telegram_peer_allowlists_validate_and_roundtrip_in_app_settings()
    {
        var protector = new MemoryProtector();
        var store = Store(protector);
        var settings = new AppSettings
        {
            Protection = SecretProtection.DpapiCurrentUser,
            Keys = [AppKey()],
            Configuration = new()
            {
                TelegramReadAllowlist = [new("user", 11), new("channel", 33)],
                TelegramWriteAllowlist = [new("chat", 22)]
            }
        };
        Assert.True(store.Save(settings).Success);
        var loaded = store.Load();
        Assert.True(loaded.Success);
        Assert.True(settings.Configuration.TelegramReadAllowlist.SequenceEqual(
            loaded.Settings!.Configuration.TelegramReadAllowlist));
        Assert.True(settings.Configuration.TelegramWriteAllowlist.SequenceEqual(
            loaded.Settings.Configuration.TelegramWriteAllowlist));
        var document = File.ReadAllText(Path.Combine(_directory, "settings.json"));
        Assert.Contains("telegramReadAllowlist", document);
        Assert.DoesNotContain("access_hash", document, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Marker, document);

        foreach (var invalid in new[]
        {
            settings.Configuration with { TelegramReadAllowlist = [new("group", 11)] },
            settings.Configuration with { TelegramReadAllowlist = [new("user", 0)] },
            settings.Configuration with { TelegramReadAllowlist = [new("user", 11), new("USER", 11)] },
            settings.Configuration with { TelegramWriteAllowlist = [new("channel", -1)] },
            settings.Configuration with { TelegramReadAllowlist = [null!] }
        })
            Assert.Equal(SettingsError.InvalidConfiguration,
                store.Save(settings with { Configuration = invalid }).Error);
    }

    [Fact]
    public void Telegram_allowlist_editor_normalizes_duplicate_peer_ids()
    {
        var service = Service();
        var editor = new SettingsEditor(service)
        {
            Configuration = service.Desired.Configuration with
            {
                TelegramReadAllowlist = [new("USER", 11), new("user", 11), new("chat", 22)]
            }
        };
        Assert.True(editor.Save().Success);
        Assert.True(new TelegramPeerAllowEntry[] { new("user", 11), new("chat", 22) }
            .SequenceEqual(service.Current.Configuration.TelegramReadAllowlist));
        Assert.True(service.Current.Configuration.TelegramReadAllowlist.SequenceEqual(
            Service().Current.Configuration.TelegramReadAllowlist));
    }
    [Fact]
    public void Missing_store_has_safe_defaults_and_explicit_path_override()
    {
        var service = Service();
        Assert.True(Directory.Exists(_directory));
        Assert.False(service.CanStartListener);
        Assert.Null(service.Authenticate(Marker));
        var config = service.Current.Configuration;
        Assert.Equal("127.0.0.1", config.Host.Bind);
        Assert.Equal(17841, config.Host.Port);
        Assert.Equal("/mcp", config.Host.Path);
        Assert.Equal(new ModuleFlags(), config.Modules);
        Assert.Empty(config.Security.AllowedOrigins);
        Assert.False(config.Security.AllowsOrigin("https://example.test"));
        Assert.True(config.Security.AllowsOrigin(null));
        Assert.Equal(30, config.Runtime.DeadlineSeconds);
        Assert.Equal(8, config.Runtime.Parallelism);
        Assert.Equal(100, config.Runtime.QueueCapacity);
        Assert.Empty(service.Current.Keys);
    }

    [Fact]
    public void Partial_document_overrides_defaults_and_preserves_empty_keys()
    {
        Assert.True(Store().Load().Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            {"version":1,"configuration":{"host":{"port":17842},"runtime":{"parallelism":4}}}
            """);
        var loaded = Store().Load();
        Assert.True(loaded.Success);
        Assert.Equal(17842, loaded.Settings!.Configuration.Host.Port);
        Assert.Equal("127.0.0.1", loaded.Settings.Configuration.Host.Bind);
        Assert.Equal(4, loaded.Settings.Configuration.Runtime.Parallelism);
        Assert.Equal(30, loaded.Settings.Configuration.Runtime.DeadlineSeconds);
        Assert.Empty(loaded.Settings.Keys);
    }

    [Fact]
    public void Generated_keys_have_256_bits_and_safe_comparison_and_formatting()
    {
        var key = AppKey();
        Assert.True(Convert.FromBase64String(key.Secret.Reveal()).Length >= 32);
        Assert.True(key.Secret.Matches(key.Secret.Reveal()));
        Assert.False(key.Secret.Matches(Marker));
        Assert.False(key.Secret.Matches(null));
        Assert.False(key.Secret.Matches(""));
        Assert.False(SecretValue.Empty.Matches(""));
        Assert.False(key.Secret.Matches(key.ClientId));
        Assert.False(key.Secret.Matches(key.KeyId));
        Assert.False(key.ToString().Contains(key.Secret.Reveal(), StringComparison.Ordinal));
        Assert.False(JsonSerializer.Serialize(key).Contains(key.Secret.Reveal(), StringComparison.Ordinal));
        Assert.False(JsonSerializer.Serialize(key.Secret).Contains(key.Secret.Reveal(), StringComparison.Ordinal));
    }

    [Fact]
    public void Shared_operator_and_client_keys_are_separate_and_persisted()
    {
        var service = Service();
        var app = AppKey();
        var op = SettingsService.GenerateKey(KeyRole.Operator);
        var client = SettingsService.GenerateKey(KeyRole.Client, "hermes", [new("office", Operation.Read)]);
        Assert.False(app.Secret.Matches(op.Secret.Reveal()));
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [app, op, client] }).Success);
        Assert.True(service.CanStartListener);
        Assert.Null(service.Authenticate(Marker));
        Assert.NotNull(service.Authenticate(app.Secret.Reveal()));
        Assert.Null(service.Authenticate(app.Secret.Reveal(), forAdministration: true));
        Assert.Null(service.Authenticate(op.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(op.Secret.Reveal(), forAdministration: true));
        Assert.Equal("hermes", service.Authenticate(client.Secret.Reveal())!.ClientId);
        Assert.Equal(client.Scopes, service.Authenticate(client.Secret.Reveal())!.Scopes);
        var reloaded = Service();
        Assert.NotNull(reloaded.Authenticate(app.Secret.Reveal()));
        Assert.NotNull(reloaded.Authenticate(op.Secret.Reveal(), forAdministration: true));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Operator_alone_does_not_enable_application_listener()
    {
        var service = Service();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [SettingsService.GenerateKey(KeyRole.Operator)] }).Success);
        Assert.False(service.CanStartListener);
    }

    [Fact]
    public void Rotation_accepts_both_during_overlap_and_expires_old_without_sleep()
    {
        var clock = new TestClock();
        var service = Service(clock);
        var old = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [old] }).Success);
        Assert.True(service.Rotate(old.KeyId, TimeSpan.FromMinutes(2), out var next).Success);
        Assert.NotNull(next);
        Assert.NotNull(service.Authenticate(old.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(next.Secret.Reveal()));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(service.Authenticate(old.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(next.Secret.Reveal()));
        Assert.False(service.Rotate(next.KeyId, TimeSpan.FromHours(1), out _).Success);
    }

    [Fact]
    public void Revocation_is_immediate_persistent_and_notifies_without_secret()
    {
        var service = Service();
        var old = AppKey();
        var other = SettingsService.GenerateKey(KeyRole.Client, "other");
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [old, other] }).Success);
        Assert.True(service.Rotate(old.KeyId, TimeSpan.FromMinutes(2), out var next).Success);
        KeyRevocation? notification = null;
        service.KeyRevoked += n => notification = n;
        service.KeyRevoked += _ => throw new InvalidOperationException(Marker);
        var result = service.Revoke(old.KeyId);
        Assert.True(result.Success);
        Assert.True(result.NotificationFailed);
        Assert.Equal(old.KeyId, notification!.KeyId);
        Assert.Null(service.Authenticate(old.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(next!.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(other.Secret.Reveal()));
        Assert.Null(Service().Authenticate(old.Secret.Reveal()));
        Assert.False((result + " " + notification).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public void Zero_overlap_and_removal_notify_key_revocation()
    {
        var service = Service();
        var key = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        var notifications = new List<KeyRevocation>();
        service.KeyRevoked += notifications.Add;
        Assert.True(service.Rotate(key.KeyId, TimeSpan.Zero, out var next).Success);
        Assert.Null(service.Authenticate(key.Secret.Reveal()));
        Assert.Contains(notifications, n => n.KeyId == key.KeyId);
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [] }).Success);
        Assert.Contains(notifications, n => n.KeyId == next!.KeyId);
        Assert.False(service.CanStartListener);
    }

    [Fact]
    public void Invalid_reload_keeps_previous_key_and_policy_snapshot()
    {
        var service = Service();
        var key = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        var before = service.Current;
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            {"version":1,"configuration":{"host":{"bind":"0.0.0.0"}}}
            """);
        Assert.False(service.Reload().Success);
        Assert.Same(before, service.Current);
        Assert.True(service.CanStartListener);
        Assert.NotNull(service.Authenticate(key.Secret.Reveal()));
        var fresh = new SettingsService(Store());
        Assert.False(fresh.Reload().Success);
        Assert.False(fresh.CanStartListener);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("localhost")]
    [InlineData("192.0.2.1")]
    public void Unsafe_bind_is_rejected_before_save(string bind)
    {
        var service = Service();
        var before = service.Current;
        var invalid = service.Desired with { Configuration = new() { Host = new() { Bind = bind } } };
        Assert.False(service.SaveAndApply(invalid).Success);
        Assert.Same(before, service.Current);
        Assert.False(service.CanStartListener);
        Assert.False(File.Exists(Path.Combine(_directory, "settings.json")));
    }

    [Fact]
    public void Invalid_security_and_limits_fail_closed()
    {
        var key = AppKey();
        AppSettings[] invalid =
        [
            new() { Configuration = new() { Security = new() { AllowedOrigins = ["*"] } } },
            new() { Configuration = new() { Security = new() { AllowedOrigins = ["https://example.test/path"] } } },
            new() { Configuration = new() { Runtime = new() { QueueCapacity = 0 } } },
            new() { Keys = [key with { Scopes = [new("host", Operation.Admin)] }] },
            new() { Keys = [key with { ClientId = key.Secret.Reveal() }] },
            new() { Keys = [key, key with { KeyId = "different-id" }] },
            new() { Keys = [key with { Secret = SecretValue.FromValue(Marker) },
                SettingsService.GenerateKey(KeyRole.Client, Marker)] },
            new() { Keys = [SettingsService.GenerateKey(KeyRole.Operator) with { Scopes = [] }] },
            new() { Keys = [key with { Secret = SecretValue.FromValue(new string(' ', 32)) }] },
            new() { Protection = (SecretProtection)99 },
            new() { Configuration = null! }
        ];
        foreach (var candidate in invalid)
            Assert.Equal(SettingsError.InvalidConfiguration, Store().Save(candidate).Error);
    }

    [Theory]
    [InlineData("{\"version\":99}")]
    [InlineData("{\"version\":1,\"configuration\":{\"security\":{\"allowAll\":true}}}")]
    [InlineData("{\"version\":1,\"configuration\":{\"security\":null}}")]
    [InlineData("{\"version\":1,\"version\":1}")]
    [InlineData("{\"version\":1,\"protection\":99}")]
    [InlineData("{}")] 
    public void Unknown_fields_versions_duplicates_and_null_security_are_rejected(string document)
    {
        Assert.True(Store().Load().Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), document);
        Assert.False(Store().Load().Success);
    }

    [Fact]
    public void Port_change_signals_restart_and_preserves_active_endpoint()
    {
        var service = Service();
        var desired = service.Desired with
        {
            Configuration = service.Desired.Configuration with
            {
                Host = new() { Port = 17842 },
                Security = new() { AllowedOrigins = ["https://example.test"] }
            }
        };
        var result = service.SaveAndApply(desired);
        Assert.True(result.Success);
        Assert.True(result.RestartRequired);
        Assert.True(service.RestartRequired);
        Assert.Equal(17841, service.Current.Configuration.Host.Port);
        Assert.Equal(17842, service.Desired.Configuration.Host.Port);
        Assert.True(service.Current.Configuration.Security.AllowsOrigin("https://example.test"));
        Assert.True(service.Reload().RestartRequired);
        var restarted = Service();
        Assert.Equal(17842, restarted.Current.Configuration.Host.Port);
        Assert.False(restarted.RestartRequired);
    }

    [Fact]
    public void Invalid_and_corrupt_input_diagnostics_do_not_expose_markers()
    {
        Assert.True(Store().Load().Success);
        var cases = new[] { "{" + Marker, "{\"version\":1,\"" + Marker + "\":true}",
            "{\"version\":1,\"configuration\":{\"host\":{\"bind\":\"" + Marker + "\"}}}" };
        foreach (var text in cases)
        {
            File.WriteAllText(Path.Combine(_directory, "settings.json"), text);
            var result = Store().Load();
            Assert.False(result.Success);
            Assert.False(result.ToString().Contains(Marker, StringComparison.Ordinal));
            Assert.False(JsonSerializer.Serialize(result).Contains(Marker, StringComparison.Ordinal));
        }
        var secret = SecretValue.FromValue(Marker);
        var settings = new AppSettings { Keys = [AppKey() with { Secret = secret }] };
        Assert.False((settings.ToString() + settings.Keys[0] + secret).Contains(Marker, StringComparison.Ordinal));
        Assert.False(JsonSerializer.Serialize(settings).Contains(Marker, StringComparison.Ordinal));
        Assert.True(Store().Save(settings).Success);
        var loaded = Store().Load();
        Assert.True(loaded.Success);
        Assert.False(JsonSerializer.Serialize(loaded).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public void Undecryptable_payload_requires_reconfiguration_and_never_falls_back()
    {
        Assert.True(Store().Load().Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            {"version":1,"protection":"DpapiCurrentUser","protectedKeys":"AA=="}
            """);
        var result = Store(new FailingProtector()).Load();
        Assert.False(result.Success);
        Assert.Equal(SettingsError.DecryptionFailedReconfigure, result.Error);
        Assert.Null(result.Settings);
        Assert.False(result.ToString().Contains(Marker, StringComparison.Ordinal));
        var service = new SettingsService(Store(new FailingProtector()));
        Assert.False(service.Reload().Success);
        Assert.False(service.CanStartListener);
    }

    [Fact]
    public void Protection_failure_keeps_persisted_and_effective_settings()
    {
        var service = Service();
        var key = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        var before = File.ReadAllBytes(Path.Combine(_directory, "settings.json"));
        var protectedStore = Store(new FailingProtector());
        var result = protectedStore.Save(service.Desired with { Protection = SecretProtection.DpapiCurrentUser });
        Assert.Equal(SettingsError.ProtectionUnavailable, result.Error);
        Assert.True(before.SequenceEqual(File.ReadAllBytes(Path.Combine(_directory, "settings.json"))));
        Assert.NotNull(service.Authenticate(key.Secret.Reveal()));
        Assert.False(result.ToString().Contains(Marker, StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [DpapiFact]
    public void Dpapi_current_user_roundtrip_and_corruption_error_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var settings = new AppSettings
        {
            Protection = SecretProtection.DpapiCurrentUser,
            Keys = [AppKey() with { Secret = SecretValue.FromValue(Marker) }]
        };
        var store = Store();
        var saved = store.Save(settings);
        Assert.True(saved.Success, saved.Error.ToString());
        var text = File.ReadAllText(Path.Combine(_directory, "settings.json"));
        Assert.False(text.Contains(Marker, StringComparison.Ordinal));
        var loaded = store.Load();
        Assert.True(loaded.Success);
        Assert.True(loaded.Settings!.Keys[0].Secret.Matches(Marker));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            {"version":1,"protection":"DpapiCurrentUser","protectedKeys":"AA=="}
            """);
        Assert.Equal(SettingsError.DecryptionFailedReconfigure, store.Load().Error);
    }

    [Fact]
    public void Windows_store_directory_and_file_allow_only_current_user()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(Store().Save(new AppSettings { Keys = [AppKey()] }).Success);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!;
        var directoryAcl = new DirectoryInfo(_directory).GetAccessControl();
        Assert.True(directoryAcl.AreAccessRulesProtected);
        Assert.Equal(sid, directoryAcl.GetOwner(typeof(SecurityIdentifier)));
        foreach (FileSystemAccessRule rule in directoryAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            Assert.Equal(sid, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        }
        var fileAcl = new FileInfo(Path.Combine(_directory, "settings.json")).GetAccessControl();
        foreach (FileSystemAccessRule rule in fileAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            Assert.Equal(sid, rule.IdentityReference);
    }

    [Fact]
    public void Encrypted_envelope_roundtrip_replacement_and_failed_reload_keep_prior_state()
    {
        var protector = new MemoryProtector();
        var store = Store(protector);
        var service = new SettingsService(store);
        Assert.True(service.Reload().Success);
        var key = AppKey() with { Secret = SecretValue.FromValue(Marker) };
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        Assert.True(service.SaveAndApply(service.Desired with { Protection = SecretProtection.DpapiCurrentUser }).Success);
        Assert.False(File.ReadAllText(Path.Combine(_directory, "settings.json")).Contains(Marker, StringComparison.Ordinal));
        Assert.True(service.Reload().Success);
        Assert.NotNull(service.Authenticate(Marker));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        var prior = service.Current;
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """
            {"version":1,"protection":"DpapiCurrentUser","protectedKeys":"AA=="}
            """);
        Assert.Equal(SettingsError.DecryptionFailedReconfigure, service.Reload().Error);
        Assert.Same(prior, service.Current);
        Assert.NotNull(service.Authenticate(Marker));
    }

    [Fact]
    public void Storage_failure_does_not_activate_or_notify_revocation()
    {
        var service = Service();
        var key = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        var before = service.Current;
        bool notified = false;
        service.KeyRevoked += _ => notified = true;
        using var locked = new FileStream(Path.Combine(_directory, "settings.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = service.Revoke(key.KeyId);
        Assert.False(result.Success);
        Assert.Equal(SettingsError.StorageUnavailable, result.Error);
        Assert.False(notified);
        Assert.Same(before, service.Current);
        Assert.NotNull(service.Authenticate(key.Secret.Reveal()));
    }

    [Fact]
    public void Concurrent_authentication_and_revocation_use_complete_snapshots()
    {
        var service = Service();
        var key = AppKey();
        Assert.True(service.SaveAndApply(service.Desired with { Keys = [key] }).Success);
        Parallel.For(0, 100, _ => _ = service.Authenticate(key.Secret.Reveal()) is null ? 0 : 1);
        Assert.True(service.Revoke(key.KeyId).Success);
        Parallel.For(0, 100, _ => Assert.Null(service.Authenticate(key.Secret.Reveal())));
    }

    private sealed class MemoryProtector : ISecretProtector
    {
        private byte[] _plaintext = [];
        private byte[] _token = [];
        public byte[] Protect(byte[] plaintext)
        {
            _plaintext = plaintext.ToArray();
            _token = RandomNumberGenerator.GetBytes(32);
            return _token.ToArray();
        }
        public byte[] Unprotect(byte[] ciphertext)
        {
            if (!ciphertext.SequenceEqual(_token)) throw new CryptographicException(Marker);
            return _plaintext.ToArray();
        }
    }

    [Fact]
    public async Task Host_rejects_missing_keys_and_secret_cli_arguments_without_echoing_them()
    {
        var empty = await RunHost(["--config-path", _directory], injectSyntheticEnvironment: true);
        Assert.Equal(1, empty.ExitCode);
        Assert.True(empty.Error.Contains("Listener startup is disabled", StringComparison.Ordinal));
        Assert.False((empty.Output + empty.Error).Contains(Marker, StringComparison.Ordinal));
        var rejected = await RunHost(["--api-key=" + Marker]);
        Assert.Equal(2, rejected.ExitCode);
        Assert.False((rejected.Output + rejected.Error).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Host_rejects_corrupt_config_without_echoing_it()
    {
        Assert.True(Store().Save(new AppSettings { Keys = [AppKey()] }).Success);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), "{" + Marker);
        var invalid = await RunHost(["--config-path", _directory]);
        Assert.Equal(1, invalid.ExitCode);
        Assert.False((invalid.Output + invalid.Error).Contains(Marker, StringComparison.Ordinal));
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunHost(string[] arguments, bool injectSyntheticEnvironment = false)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "McpHost.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (injectSyntheticEnvironment)
        {
            start.Environment["API_KEY"] = Marker;
            start.Environment["MCPHOST_API_KEY"] = Marker;
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Host smoke test exceeded its deadline.");
        }
        return (process.ExitCode, await output, await error);
    }

    public void Dispose()
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(_directory);
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(target).StartsWith("McpHost-P1B-", StringComparison.Ordinal) && Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 27, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan time) => _now += time;
    }

    private sealed class FailingProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => throw new CryptographicException(Marker);
        public byte[] Unprotect(byte[] ciphertext) => throw new CryptographicException(Marker);
    }
}
