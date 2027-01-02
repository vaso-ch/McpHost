using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Runner;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpHost.Tests;

public sealed class SettingsEditorTests : IDisposable
{
    private const string Marker = "SYNTH_P1G_SECRET_012345678901234567890123456789";
    private readonly string _path = Path.Combine(Path.GetTempPath(), "McpHost-P1G-" + Guid.NewGuid().ToString("N"));
    private SettingsService Service()
    {
        var service = new SettingsService(new SettingsStore(_path));
        Assert.True(service.Reload().Success);
        return service;
    }

    [Fact]
    public void Offline_setup_stages_keys_masks_all_views_and_separates_roles()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.False(editor.CanStartListener);
        Assert.True(editor.AddKey(KeyRole.Operator, "", ""));
        Assert.True(editor.Save().Success);
        Assert.False(service.CanStartListener);
        Assert.True(editor.AddKey(KeyRole.Client, "synthetic-client", "demo:read", SecretValue.FromValue(Marker)));
        Assert.False(service.CanStartListener); // No persistence or authentication before Save.
        Assert.False((editor + JsonSerializer.Serialize(editor) + JsonSerializer.Serialize(editor.Keys)).Contains(Marker, StringComparison.Ordinal));
        Assert.All(editor.Keys, key => Assert.Equal("••••••••", key.MaskedSecret));
        Assert.True(editor.Save().Success);
        Assert.True(editor.CanStartListener);
        Assert.NotNull(service.Authenticate(Marker));
        Assert.Null(service.Authenticate(Marker, forAdministration: true));
        var op = service.Desired.Keys.Single(k => k.Role == KeyRole.Operator);
        Assert.Null(service.Authenticate(op.Secret.Reveal()));
        Assert.NotNull(service.Authenticate(op.Secret.Reveal(), true));
        Assert.False(editor.SetScopes(op.KeyId, "demo:read"));
        Assert.False(editor.SetScopes(editor.Keys.Single(k => k.Role == KeyRole.Client).KeyId, "host:admin"));
    }

    [Fact]
    public void Enabling_demo_creates_a_separate_scoped_runner_profile()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", ""));
        editor.Configuration = editor.Configuration with { Modules = new() { Demo = true } };

        Assert.True(editor.EnsureDemoRunnerProfile(out var created));
        Assert.True(created);
        Assert.True(editor.Save().Success);
        Assert.Equal(2, service.Current.Keys.Length);
        Assert.Empty(service.Current.Keys.Single(key => key.Role == KeyRole.SharedApplication).Scopes);
        var demo = service.Current.Keys.Single(key => key.ClientId == "local-demo");
        var scope = Assert.Single(demo.Scopes);
        Assert.Equal("demo", scope.ModuleId);
        Assert.Equal(Operation.Read, scope.Operation);
        Assert.True(editor.EnsureDemoRunnerProfile(out created));
        Assert.False(created);
    }

    [Fact]
    public void Enabling_bot_creates_a_separate_scoped_runner_profile()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", ""));
        editor.Configuration = editor.Configuration with { Modules = new() { TelegramBot = true },
            TelegramBot = TelegramBotConfigurationTests.ValidBot() };
        Assert.True(editor.EnsureTelegramBotRunnerProfile(out var created));
        Assert.True(created);
        Assert.True(editor.Save().Success);
        var bot = service.Current.Keys.Single(key => key.ClientId == "local-telegram-bot");
        Assert.Equal(new KeyScope("telegram_bot", Operation.Read), Assert.Single(bot.Scopes));
        Assert.True(editor.EnsureTelegramBotRunnerProfile(out created));
        Assert.False(created);
    }

    [Fact]
    public void Enabling_telegram_user_creates_a_read_scoped_runner_profile_once()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", ""));
        editor.Configuration = editor.Configuration with { Modules = new() { TelegramUser = true } };
        Assert.True(editor.EnsureTelegramUserRunnerProfile(out var created));
        Assert.True(created);
        Assert.True(editor.Save().Success);
        var user = service.Current.Keys.Single(key => key.ClientId == "local-telegram-user");
        Assert.Equal(new KeyScope("telegram_user", Operation.Read), Assert.Single(user.Scopes));
        Assert.True(editor.EnsureTelegramUserRunnerProfile(out created));
        Assert.False(created);
    }

    [Fact]
    public void Save_distinguishes_restart_from_live_policies_and_invalid_save_keeps_prior_state()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        editor.Configuration = editor.Configuration with { Host = new() { Port = 17842 }, Modules = new() { Demo = true }, Security = new() { AllowedOrigins = ["https://allowed.test"] } };
        var result = editor.Save();
        Assert.True(result.Success);
        Assert.True(result.RestartRequired);
        Assert.Equal(17841, service.Current.Configuration.Host.Port);
        Assert.Equal(17842, service.Desired.Configuration.Host.Port);
        Assert.True(service.Current.Configuration.Modules.Demo);
        Assert.True(service.Current.Configuration.Security.AllowsOrigin("https://allowed.test"));
        var before = service.Current;
        editor.Configuration = editor.Configuration with { Runtime = new() { MaxMessageBytes = 1 } };
        Assert.False(editor.Save().Success);
        Assert.Same(before, service.Current);
        Assert.Equal(17842, Service().Current.Configuration.Host.Port);
        editor.Reset();
        Assert.Equal(1048576, editor.Configuration.Runtime.MaxMessageBytes);
    }

    [Fact]
    public void Revocation_and_rotation_are_staged_and_never_export_secret_values()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", "demo:read", SecretValue.FromValue(Marker)));
        Assert.True(editor.Save().Success);
        var id = editor.Keys.Single().KeyId;
        Assert.True(editor.Rotate(id));
        Assert.NotNull(service.Authenticate(Marker));
        Assert.True(editor.Save().Success);
        Assert.Null(service.Authenticate(Marker));
        Assert.Equal(2, editor.Keys.Length);
        var active = editor.Keys.Single(k => k.State == "active");
        Assert.True(editor.Revoke(active.KeyId));
        Assert.True(editor.Save().Success);
        Assert.False(service.CanStartListener);
        Assert.False(JsonSerializer.Serialize(editor.Keys).Contains(Marker, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SecretProtection.None)]
    [InlineData(SecretProtection.DpapiCurrentUser)]
    public void Renaming_one_connection_preserves_identity_permissions_and_the_other_key(SecretProtection protection)
    {
        var service = Service();
        var editor = new SettingsEditor(service) { Protection = protection };
        const string client = "local-telegram-user";
        var link = new TelegramWatchReceiver(client, "agent");
        editor.Configuration = editor.Configuration with
        {
            TelegramDialogCatalogClients = [client], TelegramWatchReceivers = [link]
        };
        Assert.True(editor.AddKey(KeyRole.Client, client, "telegram_user:read"));
        Assert.True(editor.AddKey(KeyRole.Client, client, "telegram_user:read", SecretValue.FromValue(Marker)));
        Assert.True(editor.Save().Success);
        var original = editor.Keys[1];
        var other = editor.Keys[0];
        var revoked = new List<KeyRevocation>();
        service.KeyRevoked += revoked.Add;
        Assert.True(editor.RenameConnection(original.KeyId, "  Рабочий профиль  "));
        Assert.Equal("Рабочий профиль", editor.Keys[1].Name);
        Assert.Null(service.Current.Keys[1].DisplayName);
        editor.Reset();
        Assert.Equal(original, editor.Keys[1]);
        Assert.True(editor.RenameConnection(original.KeyId, "Рабочий профиль"));
        Assert.True(editor.Save().Success);
        Assert.Empty(revoked);
        var restored = Service();
        var reopened = new SettingsEditor(restored);
        Assert.Equal(other, reopened.Keys[0]);
        Assert.Equal(original with { DisplayName = "Рабочий профиль" }, reopened.Keys[1]);
        Assert.Equal(original.KeyId, restored.Authenticate(Marker)?.KeyId);
        Assert.Equal(link, Assert.Single(reopened.Configuration.TelegramWatchReceivers));
        Assert.Equal(client, Assert.Single(reopened.Configuration.TelegramDialogCatalogClients));
        using var runner = new McpRunnerClient(restored);
        Assert.Contains("Рабочий профиль", runner.Profiles.Single(p => p.KeyId == original.KeyId).Label);
        Assert.True(reopened.RenameConnection(original.KeyId, ""));
        Assert.Equal(original, reopened.Keys[1]);
    }

    [Fact]
    public void Deleting_a_duplicate_is_staged_and_only_revokes_the_matching_key_on_save()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        var surviving = Guid.NewGuid().ToString("N");
        Assert.True(editor.AddKey(KeyRole.Client, "same", "demo:read", SecretValue.FromValue(Marker)));
        Assert.True(editor.AddKey(KeyRole.Client, "same", "demo:read", SecretValue.FromValue(surviving)));
        Assert.True(editor.Save().Success);
        var removed = editor.Keys[0];
        var kept = editor.Keys[1];
        var revoked = new List<KeyRevocation>();
        service.KeyRevoked += revoked.Add;
        Assert.True(editor.DeleteConnection(removed.KeyId));
        Assert.False(editor.DeleteConnection(removed.KeyId));
        Assert.NotNull(service.Authenticate(Marker));
        Assert.Empty(revoked);
        editor.Reset();
        Assert.Equal(2, editor.Keys.Length);
        Assert.True(editor.DeleteConnection(removed.KeyId));
        Assert.True(editor.Save().Success);
        Assert.Equal(removed.KeyId, Assert.Single(revoked).KeyId);
        Assert.Null(service.Authenticate(Marker));
        var restored = Service();
        Assert.Equal(kept, Assert.Single(new SettingsEditor(restored).Keys));
        Assert.Equal(kept.KeyId, restored.Authenticate(surviving)?.KeyId);
    }

    [Fact]
    public void Video_follows_runner_profile_rules_without_granting_other_rights()
    {
        var editor = new SettingsEditor(Service());
        editor.Configuration = editor.Configuration with { Modules = new() { Video = true } };
        Assert.True(editor.EnsureNewModuleProfiles());
        var profile = Assert.Single(editor.Keys);
        Assert.Equal("local-video",profile.ClientId);
        Assert.Equal("video:read",profile.Scopes);
        Assert.True(editor.Save().Success);
        Assert.True(editor.DeleteConnection(profile.KeyId));
        Assert.True(editor.EnsureNewModuleProfiles());
        Assert.Empty(editor.Keys);
    }

    [Fact]
    public void Deleting_last_runner_connection_is_not_undone_by_repeated_saves()
    {
        var editor = new SettingsEditor(Service());
        editor.Configuration = editor.Configuration with { Modules = new() { TelegramUser = true } };
        Assert.True(editor.EnsureNewModuleProfiles());
        Assert.True(editor.Save().Success);
        var key = Assert.Single(editor.Keys);
        Assert.True(editor.DeleteConnection(key.KeyId));
        for (var save = 0; save < 2; save++)
        {
            Assert.True(editor.EnsureNewModuleProfiles());
            Assert.True(editor.Save().Success);
            editor = new SettingsEditor(Service());
            Assert.True(editor.Configuration.Modules.TelegramUser);
            Assert.Empty(editor.Keys);
        }
    }

    [Fact]
    public void Shared_connection_names_survive_rotation_and_invalid_edits_are_atomic()
    {
        var service = Service();
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", "demo:read", SecretValue.FromValue(Marker)));
        Assert.True(editor.AddKey(KeyRole.Operator, "", ""));
        var shared = editor.Keys[0];
        var op = editor.Keys[1];
        Assert.False(editor.DeleteConnection(op.KeyId));
        Assert.False(editor.RenameConnection(op.KeyId, "Local"));
        Assert.False(editor.RenameConnection("missing", "Local"));
        Assert.False(editor.RenameConnection(shared.KeyId, Marker));
        Assert.False(editor.RenameConnection(shared.KeyId, "a\nb"));
        Assert.False(editor.RenameConnection(shared.KeyId, new string('x', 81)));
        Assert.Equal(shared, editor.Keys[0]);
        Assert.True(editor.RenameConnection(shared.KeyId, "Shared profile"));
        Assert.True(editor.Rotate(shared.KeyId));
        Assert.True(editor.DeleteConnection(shared.KeyId));
        Assert.True(editor.Save().Success);
        var active = editor.Keys.Single(k => k.Role == KeyRole.SharedApplication);
        Assert.Equal("Shared profile", active.Name);
        Assert.Equal("shared-application", active.ClientId);
        Assert.True(service.Rotate(active.KeyId, TimeSpan.Zero, out var next).Success);
        Assert.Equal("Shared profile", next!.DisplayName);
        Assert.Equal(op, new SettingsEditor(Service()).Keys.Single(k => k.Role == KeyRole.Operator));
    }

    [Fact]
    public void Future_integrations_are_unavailable_and_diagnostics_are_fixed()
    {
        var editor = new SettingsEditor(Service());
        Assert.False(editor.FutureModulesAvailable);
        Assert.True(editor.TelegramLoginAvailable);
        Assert.Contains("local login", editor.IntegrationNotice);
        Assert.False(editor.AddKey(KeyRole.Client, Marker, "host:admin", SecretValue.FromValue(Marker)));
        foreach (var error in Enum.GetValues<SettingsError>())
            Assert.False(SettingsEditor.ErrorMessage(error).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public void Protection_failure_does_not_save_and_has_safe_ui_diagnostic()
    {
        var service = new SettingsService(new SettingsStore(_path, new UnavailableProtection()));
        Assert.True(service.Reload().Success);
        var editor = new SettingsEditor(service);
        Assert.True(editor.AddKey(KeyRole.SharedApplication, "", "", SecretValue.FromValue(Marker)));
        Assert.True(editor.Save().Success);
        editor.Protection = SecretProtection.DpapiCurrentUser;
        var result = editor.Save();
        Assert.False(result.Success);
        Assert.Equal(SecretProtection.None, service.Desired.Protection);
        Assert.False(SettingsEditor.ErrorMessage(result.Error).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Running_host_safe_sessions_reload_and_revoke_work_across_settings_services()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var key = SettingsService.GenerateKey(KeyRole.Client, "synthetic-client", [new("demo", Operation.Read)]) with { Secret = SecretValue.FromValue(Marker) };
        var op = SettingsService.GenerateKey(KeyRole.Operator);
        Assert.True(new SettingsStore(_path).Save(new AppSettings { Keys = [key, op], Configuration = new() { Host = new() { Port = port } } }).Success);
        var hostSettings = Service();
        await using var registry = new ModuleRegistry(hostSettings, [new(new DemoReadModule(), flags => flags.Demo)]);
        await using var app = McpGateway.Build(hostSettings, registry);
        await app.StartAsync();
        try
        {
            var localSettings = Service();
            var editor = new SettingsEditor(localSettings);
            using var host = new SettingsHostClient(localSettings);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
            using var initialize = Request(HttpMethod.Post, "/mcp", key);
            initialize.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}}}""", Encoding.UTF8, "application/json");
            using var initialized = await http.SendAsync(initialize);
            Assert.Equal(HttpStatusCode.OK, initialized.StatusCode);
            var transportId = initialized.Headers.GetValues("Mcp-Session-Id").Single();
            var directory = app.Services.GetRequiredService<ISessionDirectory>();
            var safe = Assert.Single(directory.ListSessions());
            Assert.Equal("synthetic-client", safe.ClientId);
            Assert.Equal("active", safe.State);
            var serialized = JsonSerializer.Serialize(directory.ListSessions());
            Assert.False(serialized.Contains(transportId, StringComparison.Ordinal), "Safe session API must omit transport IDs.");
            Assert.False(serialized.Contains(Marker, StringComparison.Ordinal), "Safe session API must omit credentials.");
            Assert.Equal(nameof(SessionSummary), safe.ToString());
            var remote = await host.ListAsync();
            Assert.True(remote.Available);
            Assert.Single(remote.Sessions);
            foreach (var path in new[] { "/admin/sessions", "/admin/settings/reload" })
            {
                using var deniedRequest = Request(path.EndsWith("reload", StringComparison.Ordinal) ? HttpMethod.Post : HttpMethod.Get, path, key);
                using var denied = await http.SendAsync(deniedRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
            editor.Configuration = editor.Configuration with { Modules = new() { Demo = true } };
            Assert.True(editor.Save().Success);
            var applied = await host.ReloadAsync();
            Assert.True(applied.Success);
            Assert.False(applied.RestartRequired);
            Assert.True(hostSettings.Current.Configuration.Modules.Demo);
            Assert.Equal(McpHost.Contracts.Modules.ModuleState.Ready, registry.GetStatus().Single().State);
            editor.Configuration = editor.Configuration with { Host = new() { Port = port == 65535 ? port - 1 : port + 1 } };
            Assert.True(editor.Revoke(key.KeyId));
            Assert.True(editor.Save().Success);
            applied = await host.ReloadAsync();
            Assert.True(applied.Success);
            Assert.True(applied.RestartRequired);
            Assert.Empty(directory.ListSessions());
            Assert.Empty((await host.ListAsync()).Sessions);
            Assert.Null(hostSettings.Authenticate(Marker));
            Assert.Equal(port, hostSettings.Current.Configuration.Host.Port);
            using var stale = Request(HttpMethod.Post, "/mcp", key);
            stale.Headers.Add("Mcp-Session-Id", transportId);
            stale.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var rejected = await http.SendAsync(stale);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task Host_stopped_or_missing_operator_returns_unavailable_not_fake_empty_success()
    {
        var service = Service();
        using var host = new SettingsHostClient(service);
        Assert.False((await host.ListAsync()).Available);
        Assert.False((await host.ReloadAsync()).Success);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, ApiKey key)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret.Reveal());
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return request;
    }
    private sealed class UnavailableProtection : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => throw new InvalidOperationException(Marker);
        public byte[] Unprotect(byte[] ciphertext) => throw new InvalidOperationException(Marker);
    }
    public void Dispose()
    {
        var target = Path.GetFullPath(_path);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1G-", StringComparison.Ordinal) && Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }
}
