using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;
using McpHost.Core.Modules;
using McpHost.Contracts.Modules;
using McpHost.Core.Telegram;
using McpHost.Core.HostControl;
using Xunit;

namespace McpHost.Tests;

public sealed partial class TelegramTests : IDisposable
{
    private const string Marker = "SYNTH_P2A_PRIVATE_DATA";
    private static readonly byte[] Session = Encoding.UTF8.GetBytes(Marker + "_OPAQUE_BYTES");
    // All generated test data stays in the repository's ignored build output.
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "P2A-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestProtector _protector = new();
    private TelegramStore Store() => new(_path, _protector);
    private static TelegramSettings Settings(bool restore = true) => new()
    {
        ApiId = 12345, ApiHash = SecretValue.FromValue(new string('a', 32)),
        Phone = SecretValue.FromValue("+1" + new string('0', 10)), RestoreOnStartup = restore
    };

    [Fact]
    public void Protected_store_roundtrips_settings_and_replaces_whole_snapshots_without_plaintext()
    {
        var store = Store();
        using var lease = store.Acquire();
        store.SaveSettings(Settings());
        using (var session = store.OpenSession())
        {
            session.Write(Session, 0, Session.Length);
            session.Position = 0;
            session.Write(Session, 2, 8);
            session.SetLength(8);
        }
        Assert.Equal(Settings().ApiHash.Reveal(), store.LoadSettings()!.ApiHash.Reveal());
        using var restored = store.OpenSession();
        var result = new byte[restored.Length]; restored.ReadExactly(result);
        Assert.Equal(Session.AsSpan(2, 8).ToArray(), result);
        foreach (var file in Directory.GetFiles(_path, "*.dpapi"))
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain(Marker, text);
            Assert.DoesNotContain(Settings().ApiHash.Reveal(), text);
            Assert.DoesNotContain(Settings().Phone.Reveal(), text);
        }
        Assert.Empty(Directory.GetFiles(_path, "*.tmp"));
    }

    [DpapiFact]
    public void Real_dpapi_current_user_roundtrip_and_ciphertext_at_rest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new TelegramStore(_path);
        using var lease = store.Acquire();
        store.SaveSettings(Settings());
        using (var session = store.OpenSession()) session.Write(Session, 0, Session.Length);
        var bytes = File.ReadAllBytes(Path.Combine(_path, "session.dpapi"));
        Assert.NotEqual(Session, bytes);
        Assert.Equal(Session, ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        using var resumed = store.OpenSession();
        var restored = new byte[resumed.Length]; resumed.ReadExactly(restored);
        Assert.Equal(Session, restored);
        Assert.Equal(Settings().Phone.Reveal(), store.LoadSettings()!.Phone.Reveal());
    }

    [WindowsAclFact]
    public void Files_and_directory_are_owned_by_current_user_with_no_inherited_access()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = Store();
        using var lease = store.Acquire();
        store.SaveSettings(Settings());
        using (var session = store.OpenSession()) session.Write(Session, 0, Session.Length);
        using var identity = WindowsIdentity.GetCurrent();
        var directoryAcl = new DirectoryInfo(_path).GetAccessControl();
        Assert.True(directoryAcl.AreAccessRulesProtected);
        foreach (var file in Directory.GetFiles(_path).Where(f => !f.EndsWith(".lock", StringComparison.Ordinal)))
        {
            var acl = new FileInfo(file).GetAccessControl();
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(identity.User, acl.GetOwner(typeof(SecurityIdentifier)));
        }
    }

    [Fact]
    public void Protection_failure_never_writes_plaintext_or_replaces_previous_ciphertext()
    {
        var store = Store();
        using var lease = store.Acquire();
        store.SaveSettings(Settings());
        var before = File.ReadAllBytes(Path.Combine(_path, "settings.dpapi"));
        _protector.FailProtect = true;
        Assert.Throws<CryptographicException>(() => store.SaveSettings(Settings(false)));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_path, "settings.dpapi")));
        Assert.Empty(Directory.GetFiles(_path, "*.tmp"));
    }

    [Fact]
    public async Task Login_uses_local_otp_and_two_factor_prompts_and_restart_restores_without_prompting()
    {
        var factory = new FakeFactory(); var prompt = new FakePrompt();
        await using (var manager = new TelegramSessionManager(Store(), factory))
        {
            await manager.ConfigureAsync(Settings());
            await manager.LoginAsync(prompt);
            Assert.Equal("connected", manager.Status.State);
            Assert.Equal(new[] { TelegramPrompt.VerificationCode, TelegramPrompt.Password }, prompt.Requests);
            Assert.DoesNotContain(Marker, JsonSerializer.Serialize(manager.Status));
            Assert.Throws<IOException>(() => Store().Acquire());
        }
        var restoredFactory = new FakeFactory();
        await using var restored = new TelegramSessionManager(Store(), restoredFactory);
        await restored.RestoreAsync();
        Assert.Equal("connected", restored.Status.State);
        Assert.Equal(Session, restoredFactory.Initial);
        Assert.Null(restoredFactory.Prompt);
        Assert.Equal(1, restoredFactory.Calls);
    }

    [Fact]
    public async Task Default_missing_or_opted_out_settings_do_not_start_network_or_prompt()
    {
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.RestoreAsync();
        Assert.Equal("needs_auth", manager.Status.State);
        Assert.Equal(0, factory.Calls);
        await manager.ConfigureAsync(Settings(false));
        await manager.LoginAsync(new FakePrompt());
        Assert.Equal("connected", manager.Status.State);
        await manager.DisposeAsync();
        await using var restored = new TelegramSessionManager(Store(), factory);
        await restored.RestoreAsync();
        Assert.Equal("needs_auth", restored.Status.State);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task Revoked_session_returns_needs_auth_clears_material_and_never_retries_login()
    {
        await SeedAsync();
        var factory = new FakeFactory { Failure = new TelegramAuthenticationRequiredException() };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.RestoreAsync();
        Assert.Equal("needs_auth", manager.Status.State); Assert.Equal(TelegramError.SessionRevoked, manager.Status.Error); Assert.Equal(TelegramApiError.SessionRevoked, manager.Status.Gate.LastError);
        Assert.Null(factory.Prompt);
        Assert.Equal(1, factory.Calls);
        Assert.False(Store().HasSession);
        await manager.RestoreAsync();
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task Tool_request_recovers_a_dropped_transport_from_the_saved_session()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.Connection!.Drop();
        Assert.Equal("disconnected", manager.Status.State);
        Assert.True(Store().HasSession);
        var status = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        Assert.Equal("connected", status.Data!.Value.GetProperty("state").GetString());
        var result = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(result.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(2, factory.Calls);
        Assert.Equal(Session, factory.Initial);
        Assert.Null(factory.Prompt);

        factory.Connection!.Drop();
        Assert.True((await manager.GetMeAsync()).IsSuccess);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(3, factory.Calls);
    }

    [Fact]
    public async Task Host_tool_restores_a_saved_session_on_demand_when_startup_restore_is_off()
    {
        await using (var seed = new TelegramSessionManager(Store(), new FakeFactory()))
        {
            await seed.ConfigureAsync(Settings(restore: false));
            await seed.LoginAsync(new FakePrompt());
        }
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.RestoreAsync();
        Assert.Equal("needs_auth", manager.Status.State);
        Assert.Equal(0, factory.Calls);
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, manageConnection: false), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        var result = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(result.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(Session, factory.Initial);
        Assert.Null(factory.Prompt);
    }

    [Fact]
    public async Task Failed_reconnect_keeps_authorization_and_next_request_can_retry()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        var clock = new ManualClock();
        await using var manager = new TelegramSessionManager(Store(), factory, clock);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.Connection!.Drop();
        factory.Failure = new TimeoutException(Marker);
        var unavailable = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.TIMEOUT, unavailable.Error!.Code);
        Assert.True(unavailable.Error.Retryable);
        Assert.Equal(30, unavailable.Error.RetryAfterSeconds);
        Assert.Equal("disconnected", manager.Status.State);
        Assert.True(Store().HasSession);
        Assert.Equal(2, factory.Calls);

        factory.Failure = null;
        var tooSoon = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.TIMEOUT, tooSoon.Error!.Code);
        Assert.Equal(2, factory.Calls);
        clock.Advance(TelegramSessionManager.AutomaticRetryDelay);
        var recovered = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(recovered.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(3, factory.Calls);
    }

    [Fact]
    public async Task Explicit_disconnect_does_not_auto_restore_on_a_tool_request()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, manageConnection: false), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        await manager.SuspendAsync();

        var result = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED, result.Error!.Code);
        Assert.Equal(1, factory.Calls);
        Assert.True(Store().HasSession);
    }

    [Fact]
    public async Task Transport_failure_during_a_request_is_retryable_on_the_next_request()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.DropOnGetMe = true;
        var interrupted = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.UPSTREAM_UNAVAILABLE, interrupted.Error!.Code);
        Assert.True(interrupted.Error.Retryable);
        Assert.Equal("disconnected", manager.Status.State);
        Assert.True(Store().HasSession);

        factory.DropOnGetMe = false;
        var retried = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(retried.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(2, factory.Calls);
    }

    [Fact]
    public async Task Api_failure_recovers_even_when_connection_flag_is_stale()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.GetMeFailure = new IOException(Marker);
        var interrupted = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.UPSTREAM_UNAVAILABLE, interrupted.Error!.Code);
        Assert.True(factory.Connection!.IsConnected);
        Assert.Equal("disconnected", manager.Status.State);

        factory.GetMeFailure = null;
        var retried = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(retried.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(2, factory.Calls);
    }

    [Fact]
    public async Task Timed_out_request_reconnects_even_when_connection_flag_is_stale()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.GetMeFailure = new TimeoutException(Marker);
        var interrupted = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.TIMEOUT, interrupted.Error!.Code);
        Assert.True(factory.Connection!.IsConnected);
        Assert.Equal("disconnected", manager.Status.State);

        factory.GetMeFailure = null;
        var retried = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(retried.IsError);
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(2, factory.Calls);
        Assert.Null(factory.Prompt);
    }

    [Fact]
    public async Task Allowed_channel_reads_work_after_reconnect_without_listing_dialogs_first()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.Connection!.Drop();
        var history = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":33}""", caller);
        Assert.False(history.IsError);
        Assert.Equal(2, factory.Calls);
        Assert.NotEmpty(factory.ListQueries);
        Assert.Null(factory.Prompt);

        factory.Connection!.Drop();
        var message = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"channel","peer_id":33,"message_id":103}""", caller);
        Assert.Equal(3, factory.Calls);
        factory.Connection!.Drop();
        var search = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"channel","peer_id":33,"query":"text"}""", caller);
        Assert.Equal(4, factory.Calls);
        Assert.False(message.IsError);
        Assert.False(search.IsError);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":999}""", caller)).Error!.Code);
    }

    [Fact]
    public async Task Revoked_authorization_during_reconnect_does_not_retry_again()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        factory.Connection!.Drop();
        factory.Failure = new TelegramAuthenticationRequiredException();
        var denied = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED, denied.Error!.Code);
        Assert.Equal(TelegramError.SessionRevoked, manager.Status.Error);
        Assert.False(Store().HasSession);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).Error!.Code);
        Assert.Equal(2, factory.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Undecryptable_settings_or_session_fail_closed_without_network_or_raw_exception(bool settingsFailure)
    {
        await SeedAsync();
        _protector.FailUnprotect = settingsFailure; _protector.FailSessionUnprotect = !settingsFailure;
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.RestoreAsync();
        Assert.Equal(new TelegramStatus("needs_auth", TelegramError.Reconfigure), manager.Status);
        Assert.Equal(0, factory.Calls);
        Assert.DoesNotContain(Marker, manager.Status.ToString());
        await manager.LogoutAsync();
        Assert.False(Store().HasSession);
    }

    [Fact]
    public async Task Logout_disconnects_before_delete_and_prevents_late_writes_including_staging_material()
    {
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        File.WriteAllBytes(Path.Combine(_path, "session.dpapi.tmp"), [1, 2, 3]);
        await manager.LogoutAsync();
        Assert.Equal(new TelegramStatus("needs_auth"), manager.Status);
        Assert.True(factory.Connection!.Disposed);
        Assert.False(Store().HasSession);
        Assert.False(File.Exists(Path.Combine(_path, "session.dpapi.tmp")));
        Assert.Throws<ObjectDisposedException>(() => factory.Stream!.Write(Session, 0, Session.Length));
        Assert.False(Store().HasSession);
        using var lease = Store().Acquire();
        Assert.NotNull(Store().LoadSettings()); // Logout retains app credentials.
    }

    [Fact]
    public async Task Cancellation_disposes_the_client_releases_lease_and_has_safe_status()
    {
        var factory = new FakeFactory { WaitForCancellation = true };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        using var cancel = new CancellationTokenSource();
        var login = manager.LoginAsync(new FakePrompt(), cancel.Token);
        await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new TelegramStatus("needs_auth", TelegramError.Cancelled), manager.Status);
        Assert.True(factory.Connection!.Disposed);
        using var lease = Store().Acquire();
    }

    [Fact]
    public async Task Swallowed_session_write_failure_cannot_report_connected()
    {
        var factory = new FakeFactory { BeforeSave = () => _protector.FailProtect = true };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        Assert.Equal(new TelegramStatus("needs_auth", TelegramError.StorageUnavailable), manager.Status);
        Assert.True(factory.Connection!.Disposed);
        Assert.False(Store().HasSession);
    }

    [Fact]
    public async Task Second_manager_cannot_open_or_clear_an_active_session()
    {
        await using var first = new TelegramSessionManager(Store(), new FakeFactory());
        await first.ConfigureAsync(Settings());
        await first.LoginAsync(new FakePrompt());
        var secondFactory = new FakeFactory();
        await using var second = new TelegramSessionManager(Store(), secondFactory);
        await second.RestoreAsync();
        Assert.Equal(TelegramError.StorageUnavailable, second.Status.Error);
        await second.LogoutAsync();
        Assert.Equal(TelegramError.StorageUnavailable, second.Status.Error);
        Assert.Equal("connected", first.Status.State);
        Assert.True(Store().HasSession);
        Assert.Equal(0, secondFactory.Calls);
    }

    [Fact]
    public async Task Explicit_handoff_reuses_the_protected_session_without_startup_restore_opt_in()
    {
        await using var tray = new TelegramSessionManager(Store(), new FakeFactory());
        await tray.ConfigureAsync(Settings(restore: false));
        await tray.LoginAsync(new FakePrompt());
        Assert.Equal("connected", tray.Status.State);
        await using var host = new TelegramSessionManager(Store(), new FakeFactory());
        await host.RestoreAsync();
        Assert.NotEqual("connected", host.Status.State);
        await tray.SuspendAsync();
        await host.ResumeAsync();
        Assert.Equal("connected", host.Status.State);
        Assert.True((await host.GetMeAsync()).IsSuccess);
        var settings = ModuleSettings(true, out var secret);
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(host), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).IsError);
        await tray.ResumeAsync();
        Assert.Equal(TelegramError.StorageUnavailable, tray.Status.Error);
    }

    [Fact]
    public async Task Shared_host_module_keeps_the_tray_connection_when_module_stops()
    {
        var factory = new FakeFactory();
        await using var shared = new TelegramSessionManager(Store(), factory);
        await shared.ConfigureAsync(Settings(restore: false));
        await shared.LoginAsync(new FakePrompt());
        Assert.Equal("connected", shared.Status.State);
        var connection = factory.Connection;
        Assert.NotNull(connection);

        await using var module = new TelegramUserModule(shared, manageConnection: false);
        await module.StartAsync(CancellationToken.None);
        Assert.Equal("connected", shared.Status.State);
        Assert.True((await shared.GetMeAsync()).IsSuccess);
        await module.StopAsync(CancellationToken.None);
        Assert.Equal("connected", shared.Status.State);
        Assert.False(connection.Disposed);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task In_process_host_reports_the_same_connected_telegram_session()
    {
        var factory = new FakeFactory();
        await using var shared = new TelegramSessionManager(Store(), factory);
        await shared.ConfigureAsync(Settings(restore: false));
        await shared.LoginAsync(new FakePrompt());

        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var store = new SettingsStore(_path);
        var key = SettingsService.GenerateKey(KeyRole.SharedApplication);
        var op = SettingsService.GenerateKey(KeyRole.Operator);
        Assert.True(store.Save(new AppSettings
        {
            Keys = [key, op],
            Configuration = new() { Host = new() { Port = port }, Modules = new() { TelegramUser = true } }
        }).Success);
        using var controller = new HostController(store, new InProcessHostRunner(shared));
        try
        {
            await controller.StartHostAsync();
            Assert.Equal(TrayHostState.Ready, controller.State);
            Assert.Equal("connected", controller.Status!.Modules["telegram_user"].Connection);
            Assert.Equal(1, factory.Calls);
            await controller.StopHostAsync();
            Assert.Equal("connected", shared.Status.State);
            Assert.True((await shared.GetMeAsync()).IsSuccess);
        }
        finally
        {
            if (controller.State == TrayHostState.Ready) await controller.StopHostAsync();
        }
    }

    [Fact]
    public async Task Raw_library_errors_and_credentials_are_absent_from_public_status_and_serialization()
    {
        var factory = new FakeFactory { Failure = new InvalidOperationException(Marker) };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        Assert.Equal("needs_auth", manager.Status.State); Assert.Equal(TelegramError.LoginFailed, manager.Status.Error); Assert.Equal(TelegramApiError.ApiFailed, manager.Status.Gate.LastError);
        var text = JsonSerializer.Serialize(manager.Status) + JsonSerializer.Serialize(Settings()) + Settings();
        Assert.DoesNotContain(Marker, text);
        Assert.DoesNotContain(Settings().ApiHash.Reveal(), text);
        Assert.DoesNotContain(Settings().Phone.Reveal(), text);
        Assert.DoesNotContain("12345", text);
    }

    [Fact]
    public async Task Real_adapter_constructs_and_disposes_without_network_or_default_session_file()
    {
        var store = Store(); using var lease = store.Acquire();
        using var stream = store.OpenSession();
        await using (var connection = new WTelegramConnectionFactory().Create(Settings(), stream, null, default))
            Assert.False(connection.IsConnected);
        Assert.False(store.HasSession);
        Assert.Single(Directory.GetFiles(_path)); // Only the process lease; no default WTelegram file.
    }

    [Fact]
    public async Task Invalid_library_session_never_falls_back_to_interactive_login()
    {
        await SeedAsync(); // Synthetic opaque bytes, deliberately not a WTelegram session.
        var prompt = new FakePrompt();
        await using var manager = new TelegramSessionManager(Store());
        await manager.LoginAsync(prompt);
        Assert.Equal("needs_auth", manager.Status.State);
        Assert.Empty(prompt.Requests);
        Assert.DoesNotContain(Marker, manager.Status.ToString());
    }

    [Fact]
    public async Task Persistence_failure_after_login_removes_connected_status()
    {
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        Assert.Equal("connected", manager.Status.State);
        _protector.FailProtect = true;
        Assert.Throws<IOException>(() => factory.Stream!.Write(Session, 0, Session.Length));
        Assert.Equal(new TelegramStatus("needs_auth", TelegramError.StorageUnavailable), manager.Status);
        await manager.LogoutAsync();
        Assert.False(Store().HasSession);
    }
    [Fact]
    public async Task Api_gate_serializes_calls_and_exposes_waiting_queue_depth()
    {
        var gate = new TelegramApiGate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0; var maximum = 0;
        async Task<int> Call(CancellationToken token)
        {
            var count = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, count);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            Interlocked.Decrement(ref active);
            return count;
        }
        var first = gate.ExecuteAsync(Call);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = gate.ExecuteAsync(Call);
        var third = gate.ExecuteAsync(Call);
        await SpinWaitAsync(() => gate.Status.QueueDepth == 2);
        Assert.Equal(2, gate.Status.QueueDepth);
        release.SetResult();
        var results = await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.True(result.IsSuccess));
        Assert.Equal(1, maximum);
        Assert.Equal(0, gate.Status.QueueDepth);
    }

    [Fact]
    public async Task Cancelled_waiter_leaves_queue_without_running()
    {
        var gate = new TelegramApiGate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.ExecuteAsync(async _ => { entered.SetResult(); await release.Task; return 1; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var ran = false;
        var waiting = gate.ExecuteAsync(_ => { ran = true; return Task.FromResult(2); }, cancel.Token);
        await SpinWaitAsync(() => gate.Status.QueueDepth == 1);
        cancel.Cancel();
        Assert.Equal(TelegramApiError.Cancelled, (await waiting).Error);
        Assert.False(ran);
        Assert.Equal(0, gate.Status.QueueDepth);
        release.SetResult();
        Assert.True((await first).IsSuccess);
    }

    [Fact]
    public async Task Session_login_uses_the_shared_api_gate()
    {
        var factory = new FakeFactory { WaitForCancellation = true };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        using var cancel = new CancellationTokenSource();
        var login = manager.LoginAsync(new FakePrompt(), cancel.Token);
        await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var nextCall = manager.ApiGate.ExecuteAsync(_ => Task.FromResult(7));
        await SpinWaitAsync(() => manager.Status.Gate.QueueDepth == 1);
        Assert.False(nextCall.IsCompleted);
        cancel.Cancel();
        await login.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TelegramError.Cancelled, manager.Status.Error);
        Assert.Equal(7, (await nextCall.WaitAsync(TimeSpan.FromSeconds(5))).Value);
        Assert.Equal(0, manager.Status.Gate.QueueDepth);
    }
    [Fact]
    public async Task Api_gate_maps_flood_and_timeout_without_exposing_exception_content()
    {
        var gate = new TelegramApiGate();
        var flood = await gate.ExecuteAsync<int>(_ => Task.FromException<int>(new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42)));
        Assert.Equal(TelegramApiError.FloodWait, flood.Error);
        Assert.Equal("FloodWait", gate.Status.LastErrorCode);
        Assert.Equal("Telegram rate limit; retry later.", gate.Status.LastErrorMessage);
        var timeout = await gate.ExecuteAsync<int>(_ => Task.FromException<int>(new TimeoutException(Marker)));
        Assert.Equal(TelegramApiError.Timeout, timeout.Error);
        Assert.Equal("Timeout", gate.Status.LastErrorCode);
        var text = JsonSerializer.Serialize(gate.Status) + flood + timeout;
        Assert.DoesNotContain(Marker, text);
        Assert.Equal(420, gate.Status.RpcCode);
        Assert.Equal("", gate.Status.RpcToken);
    }

    [Theory]
    [InlineData(400, "MESSAGE_ID_INVALID", TelegramApiError.NotFound, null, null)]
    [InlineData(403, "MESSAGE_DELETE_FORBIDDEN", TelegramApiError.PeerUnavailable, "MESSAGE_DELETE_FORBIDDEN", null)]
    [InlineData(420, "FLOOD_WAIT_17", TelegramApiError.FloodWait, null, 17)]
    [InlineData(420, "SLOWMODE_WAIT_5", TelegramApiError.FloodWait, null, 5)]
    public async Task Api_gate_preserves_safe_rpc_reason_and_retry_delay(int code, string token,
        TelegramApiError expected, string? reason, int? retryAfter)
    {
        var gate = new TelegramApiGate();
        var result = await gate.ExecuteAsync<int>(_ => Task.FromException<int>(new TL.RpcException(code, token)),
            correlationId: "test-correlation");
        Assert.Equal(expected, result.Error);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(retryAfter, result.RetryAfterSeconds);
        Assert.Equal(code, gate.Status.RpcCode);
        Assert.Equal(token, gate.Status.RpcToken);
        Assert.Equal("test-correlation", gate.Status.CorrelationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Login_api_failures_become_safe_session_outcomes(bool flood)
    {
        var failure = flood ? (Exception)new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42)
            : new TimeoutException(Marker);
        var factory = new FakeFactory { Failure = failure };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        Assert.Equal("needs_auth", manager.Status.State);
        Assert.Equal(flood ? TelegramError.FloodWait : TelegramError.Timeout, manager.Status.Error);
        Assert.Equal(flood ? TelegramApiError.FloodWait : TelegramApiError.Timeout, manager.Status.Gate.LastError);
        Assert.True(factory.Connection!.Disposed);
        var status = JsonSerializer.Serialize(manager.Status);
        Assert.DoesNotContain(Marker, status);
        Assert.DoesNotContain(Settings().ApiHash.Reveal(), status);
        Assert.DoesNotContain(Settings().Phone.Reveal(), status);
    }

    private static async Task SpinWaitAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
    private SettingsService ModuleSettings(bool enabled, out string secret)
    {
        var service = new SettingsService(new SettingsStore(Path.Combine(_path, "app")));
        var key = SettingsService.GenerateKey(KeyRole.Client, "telegram-test-client",
            [new(TelegramUserModule.ModuleId, Operation.Read)]);
        secret = key.Secret.Reveal();
        Assert.True(service.SaveAndApply(new AppSettings
        {
            Keys = [key], Configuration = new() { Modules = new() { TelegramUser = enabled },
                TelegramReadAllowlist = [new("user", 11), new("chat", 22),
                    new("channel", 33), new("channel", 44)] }
        }).Success);
        return service;
    }

    [Fact]
    public void Send_operation_identity_is_stable_and_separates_key_from_text()
    {
        var first = new TelegramSendQuery(new("user", 11), "hello", null, "a:");
        var second = new TelegramSendQuery(new("user", 11), ":hello", null, "a");
        Assert.Equal(first.OperationId(123), first.OperationId(123));
        Assert.NotEqual(first.OperationId(123), second.OperationId(123));
        Assert.NotEqual(first.OperationId(123), first.OperationId(124));
    }

    [Fact]
    public async Task All_dialogs_requires_explicit_client_permission_and_does_not_allow_message_access()
    {
        var settings = ModuleSettings(true, out var secret);
        var client = settings.Desired.Keys.Single().ClientId;
        var other = SettingsService.GenerateKey(KeyRole.Client, "second-reader", [new("telegram_user", Operation.Read)]);
        var writer = SettingsService.GenerateKey(KeyRole.Client, "writer", [new("telegram_user", Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [.. settings.Desired.Keys, other, writer],
            Configuration = settings.Desired.Configuration with { TelegramReadAllowlist = [] }
        }).Success);
        var editor = new SettingsEditor(settings);
        Assert.Equal(new[] { "second-reader", client }, editor.TelegramCatalogReaders);
        Assert.Empty(editor.Configuration.TelegramDialogCatalogClients);
        var factory = new FakeFactory();
        var clock = new ManualClock();
        await using var manager = new TelegramSessionManager(Store(), factory, clock);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
                catalogClients: () => settings.Current.Configuration.TelegramDialogCatalogClients), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var second = registry.Authenticate(other.Secret.Reveal())!;
        const string tool = TelegramUserModule.ListAllDialogsTool;
        Assert.DoesNotContain(registry.ListTools(caller), t => t.Name == tool);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, "{}", caller)).Error!.Code);
        Assert.Empty(factory.ListQueries);
        editor.Configuration = editor.Configuration with { TelegramDialogCatalogClients = [client] };
        Assert.True(editor.Save().Success);
        Assert.True(settings.Reload().Success);
        Assert.Contains(registry.ListTools(caller), t => t.Name == tool && t.Access == ToolAccess.Read);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, "{}", second)).Error!.Code);
        foreach (var invalid in new[] { """{"limit":101}""", """{"folder":"archived"}""", """{"cursor":"bad"}""",
            """{"client_id":"telegram-test-client"}""", """{"limit":1,"limit":3}""" })
            Assert.NotNull((await registry.ExecuteAsync(tool, invalid, caller)).ProtocolError);
        Assert.Empty(factory.ListQueries);

        var first = (await registry.ExecuteAsync(tool, """{"limit":2}""", caller)).Data!.Value;
        var dialogs = first.GetProperty("dialogs");
        Assert.Equal(2, dialogs.GetArrayLength());
        Assert.Equal("Safe User", dialogs[0].GetProperty("title").GetString());
        Assert.Equal(new[] { "Main", "People" }, dialogs[0].GetProperty("folders").EnumerateArray()
            .Select(f => f.GetProperty("title").GetString()));
        Assert.Equal("group", dialogs[1].GetProperty("kind").GetString());
        Assert.Equal(new[] { "peer_id", "peer_type", "kind", "title", "folders" },
            dialogs[0].EnumerateObject().Select(p => p.Name));
        var next = JsonSerializer.Serialize(new { cursor = first.GetProperty("next_cursor").GetString() });
        editor.Configuration = editor.Configuration with { TelegramDialogCatalogClients = [client, other.ClientId] };
        Assert.True(editor.Save().Success);
        Assert.True((await registry.ExecuteAsync(tool, next, second)).IsError);
        var last = (await registry.ExecuteAsync(tool, next, caller)).Data!.Value;
        Assert.Equal(JsonValueKind.Null, last.GetProperty("next_cursor").ValueKind);
        var tail = last.GetProperty("dialogs");
        Assert.Equal("supergroup", tail[0].GetProperty("kind").GetString());
        Assert.Equal("channel", tail[0].GetProperty("peer_type").GetString());
        Assert.Equal("channel", tail[1].GetProperty("kind").GetString());
        Assert.Equal("Archived", tail[1].GetProperty("folders")[0].GetProperty("title").GetString());
        Assert.Equal(new[] { 0, 1 }, factory.ListQueries.Select(q => q.FolderId));
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"mark_read":true}""", caller)).Error!.Code);
        Assert.Empty(factory.HistoryQueries);

        var page = (await registry.ExecuteAsync(tool, """{"limit":1}""", caller)).Data!.Value;
        var expired = JsonSerializer.Serialize(new { cursor = page.GetProperty("next_cursor").GetString() });
        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.True((await registry.ExecuteAsync(tool, expired, caller)).IsError);
        editor.Configuration = editor.Configuration with { TelegramDialogCatalogClients = [] };
        Assert.True(editor.Save().Success);
        Assert.DoesNotContain(registry.ListTools(caller), t => t.Name == tool);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, "{}", caller)).Error!.Code);
    }

    [Fact]
    public async Task Catalog_pages_across_telegram_offsets_and_resets_on_reconnect()
    {
        var factory = new FakeFactory
        {
            MainDialogs = Enumerable.Range(1, 205).Select(id => new TelegramDialogSummary(id, "user", $"User {id}", 0)).ToArray()
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        var peers = new List<TelegramCatalogEntry>();
        string? next = null;
        do
        {
            var result = await manager.ListAllDialogsAsync("reader", 37, next);
            Assert.True(result.IsSuccess);
            var page = result.Value!;
            Assert.InRange(page.Dialogs.Count, 1, 37);
            peers.AddRange(page.Dialogs);
            next = page.NextCursor;
        } while (next is not null);
        Assert.Equal(Enumerable.Range(1, 205).Select(id => (long)id), peers.Take(205).Select(d => d.PeerId));
        Assert.Equal("Archived Channel", Assert.Single(peers.Skip(205)).Title);
        Assert.Equal(new[] { 0, 0, 0, 1 }, factory.ListQueries.Select(q => q.FolderId));
        var oldCursor = (await manager.ListAllDialogsAsync("reader", 1, null)).Value!.NextCursor;
        Assert.NotNull(oldCursor);
        await manager.SuspendAsync();
        await manager.ResumeAsync();
        Assert.Equal("connected", manager.Status.State);
        Assert.Equal(TelegramApiError.PeerUnavailable, (await manager.ListAllDialogsAsync("reader", 1, oldCursor)).Error);
    }

    [Fact]
    public async Task Catalog_permission_revocation_cancels_in_flight_page()
    {
        var settings = ModuleSettings(true, out var secret);
        var editor = new SettingsEditor(settings);
        editor.Configuration = editor.Configuration with { TelegramDialogCatalogClients = editor.TelegramCatalogReaders };
        Assert.True(editor.Save().Success);
        var factory = new FakeFactory { ListRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings, [new(new TelegramUserModule(manager,
            catalogClients: () => settings.Current.Configuration.TelegramDialogCatalogClients), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var request = registry.ExecuteAsync(TelegramUserModule.ListAllDialogsTool, "{}", registry.Authenticate(secret));
        await factory.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        editor.Configuration = editor.Configuration with { TelegramDialogCatalogClients = [] };
        Assert.True(editor.Save().Success);
        factory.ListRelease.SetResult();
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await request).Error!.Code);
    }

    [Fact]
    public async Task Folder_catalog_and_folder_id_list_only_allowed_peers()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var folders = await registry.ExecuteAsync(TelegramUserModule.ListFoldersTool, "{}", caller);
        Assert.False(folders.IsError);
        Assert.Contains(folders.Data!.Value.GetProperty("folders").EnumerateArray(), item => item.GetProperty("id").GetInt32() == 3);
        var users = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            """{"folder_id":3}""", caller);
        Assert.False(users.IsError);
        Assert.Equal(11, users.Data!.Value.GetProperty("dialogs")[0].GetProperty("peer_id").GetInt64());
        Assert.Contains(factory.ListQueries, query => query.FolderId == 3);
    }

    [Fact]
    public async Task History_options_control_cursor_and_pass_read_marker_intent()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var stationary = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":33,"limit":1,"advance_cursor":false,"mark_read":true}""", caller);
        Assert.False(stationary.IsError);
        Assert.Equal(JsonValueKind.String, stationary.Data!.Value.GetProperty("next_cursor").ValueKind);
        Assert.True(Assert.Single(factory.HistoryQueries).MarkRead);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":999,"mark_read":true}""", caller)).Error!.Code);
        Assert.Single(factory.HistoryQueries);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.SendMessageTool,
            """{"peer_type":"channel","peer_id":33,"text":"hello","idempotency_key":"read-only"}""", caller)).Error!.Code);
        Assert.Empty(factory.SendQueries);
        var noAdvance = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"limit":1,"advance_cursor":false}""", caller);
        Assert.False(noAdvance.IsError);
        Assert.Equal(JsonValueKind.String, noAdvance.Data!.Value.GetProperty("next_cursor").ValueKind);
        Assert.False(factory.HistoryQueries[^1].MarkRead);
        var advancing = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"limit":1,"advance_cursor":true}""", caller);
        Assert.False(advancing.IsError);
        Assert.Equal(JsonValueKind.String, advancing.Data!.Value.GetProperty("next_cursor").ValueKind);
        Assert.False(factory.HistoryQueries[^1].MarkRead);
    }

    [Fact]
    public async Task Checklist_sends_native_todo_with_write_policy_and_safe_errors()
    {
        const string tool = TelegramUserModule.CreateChecklistTool;
        var settings = ModuleSettings(true, out var readSecret);
        var key = SettingsService.GenerateKey(KeyRole.Client, "checklist", [new("telegram_user", Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [.. settings.Desired.Keys, key],
            Configuration = settings.Desired.Configuration with { TelegramWriteAllowlist = [new("user", 11)] }
        }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        var module = new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
            () => settings.Current.Configuration.TelegramWriteAllowlist, () => settings.Current.Configuration.Modules.WriteEnabled);
        await using var registry = new ModuleRegistry(settings, [new(module, f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(key.Secret.Reveal())!;
        var reader = registry.Authenticate(readSecret)!;
        const string valid = """{"peer_type":"user","peer_id":11,"title":"Покупки","items":["Молоко","Хлеб"],"others_can_complete":true,"reply_to":7,"idempotency_key":"list-1"}""";
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, valid, caller)).Error!.Code);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Modules = settings.Current.Configuration.Modules with { WriteEnabled = true } }
        }).Success);
        Assert.Contains(registry.ListTools(caller), t => t.Name == tool && t.Access == ToolAccess.Write);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, valid, reader)).Error!.Code);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool, valid.Replace("11,", "12,"), caller)).Error!.Code);
        Assert.Empty(factory.SendQueries);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", reader)).IsError);
        var result = await registry.ExecuteAsync(tool, valid, caller);
        Assert.False(result.IsError);
        Assert.Equal("sent", result.Data!.Value.GetProperty("status").GetString());
        Assert.Equal(104, result.Data.Value.GetProperty("message_id").GetInt32());
        var sent = Assert.Single(factory.SendQueries);
        Assert.Equal(key.ClientId, sent.ClientId);
        Assert.NotEqual(sent.OperationId(123), (sent with { ClientId = "other" }).OperationId(123));
        Assert.Equal(7, sent.ReplyTo);
        Assert.Equal("", sent.Text);
        var draft = Assert.IsType<TelegramChecklistDraft>(sent.Checklist);
        var media = WTelegramConnectionFactory.ChecklistMedia(draft);
        Assert.Equal("Покупки", media.todo.title.text);
        Assert.Equal(new[] { 1, 2 }, media.todo.list.Select(item => item.id));
        Assert.Equal(new[] { "Молоко", "Хлеб" }, media.todo.list.Select(item => item.title.text));
        Assert.Equal(TL.TodoList.Flags.others_can_complete, media.todo.flags);
        Assert.Equal(sent.OperationId(123), (sent with { Checklist = draft with { Items = draft.Items.ToArray() } }).OperationId(123));
        Assert.NotEqual(sent.OperationId(123), (sent with { Checklist = draft with { Items = ["Хлеб"] } }).OperationId(123));
        Assert.NotEqual(sent.OperationId(123), (sent with { Checklist = null }).OperationId(123));
        factory.SendFailure = new TL.RpcException(403, "PREMIUM_ACCOUNT_REQUIRED");
        var denied = await registry.ExecuteAsync(tool, valid, caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, denied.Error!.Code);
        Assert.Equal("PREMIUM_ACCOUNT_REQUIRED", denied.Error.Reason);
        factory.SendFailure = null;
        factory.SendOutcomeUnknown = true;
        var uncertain = await registry.ExecuteAsync(tool, valid, caller);
        Assert.Equal(ToolErrorCode.OUTCOME_UNKNOWN, uncertain.Error!.Code);
        Assert.False(uncertain.Error.Retryable);
        Assert.Equal(3, factory.SendQueries.Count);
    }

    [Fact]
    public void Checklist_validates_items_title_flags_and_disallows_text_payloads()
    {
        var module = new TelegramUserModule(null!);
        bool Valid(string title, object items, object? append = null, string key = "once") =>
            module.ValidateArguments(TelegramUserModule.CreateChecklistTool, JsonSerializer.SerializeToElement(new
            {
                peer_type = "chat", peer_id = 22, title, items, others_can_append = append ?? false, idempotency_key = key
            }));
        Assert.True(Valid(new string('a', 255), Enumerable.Repeat(new string('b', 200), 30), true));
        Assert.False(Valid(" ", new[] { "abc" }));
        Assert.False(Valid(new string('a', 256), new[] { "abc" }));
        Assert.False(Valid("title", Array.Empty<string>()));
        Assert.False(Valid("title", Enumerable.Repeat("item", 31)));
        Assert.False(Valid("title", new[] { " " }));
        Assert.False(Valid("title", new[] { new string('b', 201) }));
        Assert.False(Valid("title", new[] { 12 }));
        Assert.False(Valid("title", new[] { "abc" }, "true"));
        Assert.False(Valid("title", new[] { "abc" }, key: ""));
        Assert.False(module.ValidateArguments(TelegramUserModule.CreateChecklistTool, JsonDocument.Parse(
            """{"peer_type":"user","peer_id":11,"text":"plain","idempotency_key":"once"}""").RootElement));
        Assert.False(module.ValidateArguments(TelegramUserModule.SendMessageTool, JsonDocument.Parse(
            """{"peer_type":"user","peer_id":11,"title":"title","items":["milk"],"text":"plain","idempotency_key":"once"}""").RootElement));
    }

    [Fact]
    public async Task Send_requires_write_policy_scope_and_peer_allowlist()
    {
        var settings = ModuleSettings(true, out _);
        var writeKey = SettingsService.GenerateKey(KeyRole.Client, "telegram-writer",
            [new(TelegramUserModule.ModuleId, Operation.Read), new(TelegramUserModule.ModuleId, Operation.Write)]);
        var secret = writeKey.Secret.Reveal();
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [writeKey],
            Configuration = settings.Desired.Configuration with
            {
                Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true },
                TelegramWriteAllowlist = [new("user", 11)]
            }
        }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                () => settings.Capture().Settings.Configuration.Modules.WriteEnabled), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var marked = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"mark_read":true}""", caller);
        Assert.False(marked.IsError);
        Assert.True(factory.HistoryQueries[^1].MarkRead);
        const string valid = """{"peer_type":"user","peer_id":11,"text":"hello","idempotency_key":"once"}""";
        var sent = await registry.ExecuteAsync(TelegramUserModule.SendMessageTool, valid, caller);
        Assert.False(sent.IsError);
        Assert.Equal("sent", sent.Data!.Value.GetProperty("status").GetString());
        Assert.Single(factory.SendQueries);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.SendMessageTool,
            """{"peer_type":"chat","peer_id":22,"text":"hello","idempotency_key":"once"}""", caller)).Error!.Code);
        Assert.Single(factory.SendQueries);
        Assert.True(settings.SaveAndApply(settings.Desired with
        { Keys = [writeKey with { Scopes = [new(TelegramUserModule.ModuleId, Operation.Read)] }] }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.SendMessageTool, valid, caller)).Error!.Code);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [writeKey] }).Success);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with { Modules = settings.Desired.Configuration.Modules with { WriteEnabled = false } }
        }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.SendMessageTool, valid, caller)).Error!.Code);
        Assert.Single(factory.SendQueries);
    }

    [Fact]
    public async Task Delete_requires_write_policy_and_valid_peer_message()
    {
        var settings = ModuleSettings(true, out _);
        var writeKey = SettingsService.GenerateKey(KeyRole.Client, "telegram-delete",
            [new(TelegramUserModule.ModuleId, Operation.Read), new(TelegramUserModule.ModuleId, Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [writeKey],
            Configuration = settings.Desired.Configuration with
            {
                Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true },
                TelegramWriteAllowlist = [new("user", 11)]
            }
        }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                () => settings.Capture().Settings.Configuration.Modules.WriteEnabled), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(writeKey.Secret.Reveal())!;
        const string valid = """{"peer_type":"user","peer_id":11,"message_id":103,"revoke":true}""";
        var deleted = await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool, valid, caller);
        Assert.False(deleted.IsError);
        Assert.Equal("deleted", deleted.Data!.Value.GetProperty("status").GetString());
        Assert.True(Assert.Single(factory.DeleteQueries).Revoke);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool,
            """{"peer_type":"chat","peer_id":22,"message_id":103}""", caller)).Error!.Code);
        var missing = await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":999}""", caller);
        Assert.False(missing.IsError);
        Assert.Equal("not_deleted", missing.Data!.Value.GetProperty("status").GetString());
        var repeated = await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool, valid, caller);
        Assert.False(repeated.IsError);
        Assert.Equal("not_deleted", repeated.Data!.Value.GetProperty("status").GetString());
        Assert.Single(factory.DeleteQueries);
        Assert.True(settings.SaveAndApply(settings.Desired with
        { Keys = [writeKey with { Scopes = [new(TelegramUserModule.ModuleId, Operation.Read)] }] }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool, valid, caller)).Error!.Code);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [writeKey] }).Success);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Modules = settings.Desired.Configuration.Modules with { WriteEnabled = false } }
        }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool, valid, caller)).Error!.Code);
        Assert.Single(factory.DeleteQueries);
    }

    [Fact]
    public async Task History_pages_reach_old_checklist_and_get_message_preserves_items()
    {
        var settings = ModuleSettings(true, out var secret);
        var checklist = new TelegramChecklistSummary("Release",
            [new(1, "Build", true), new(2, "Publish", false)]);
        var factory = new FakeFactory
        {
            MessagesOverride =
            [
                new(103, "2026-10-20T12:00:00Z", "New", null),
                new(102, "2026-09-01T12:00:00Z", "Middle", null),
                new(101, "2026-07-01T12:00:00Z", "", new("checklist", null, null, null), checklist)
            ]
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        string? cursor = null;
        var ids = new List<int>();
        do
        {
            var page = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
                JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, limit = 1, cursor }), caller);
            Assert.False(page.IsError);
            ids.AddRange(page.Data!.Value.GetProperty("messages").EnumerateArray()
                .Select(row => row.GetProperty("id").GetInt32()));
            cursor = page.Data.Value.GetProperty("next_cursor").GetString();
            if (cursor is null)
            {
                var old = page.Data.Value.GetProperty("messages")[0];
                Assert.Equal("Release", old.GetProperty("checklist").GetProperty("title").GetString());
                Assert.True(old.GetProperty("checklist").GetProperty("items")[0]
                    .GetProperty("completed").GetBoolean());
            }
        } while (cursor is not null);
        Assert.Equal(new[] { 103, 102, 101 }, ids);
        var message = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":101}""", caller);
        Assert.False(message.IsError);
        Assert.False(message.Data!.Value.GetProperty("checklist").GetProperty("items")[1]
            .GetProperty("completed").GetBoolean());
    }

    [Fact]
    public async Task Bulk_delete_accepts_320_exact_ids_and_rejects_unsafe_requests()
    {
        var settings = ModuleSettings(true, out _);
        var writeKey = SettingsService.GenerateKey(KeyRole.Client, "telegram-bulk-delete",
            [new(TelegramUserModule.ModuleId, Operation.Read), new(TelegramUserModule.ModuleId, Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [writeKey],
            Configuration = settings.Desired.Configuration with
            {
                Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true },
                TelegramWriteAllowlist = [new("user", 11)]
            }
        }).Success);
        var factory = new FakeFactory
        {
            MessagesOverride = Enumerable.Range(1, 320).Select(id =>
                new TelegramMessageSummary(id, "2026-10-01T00:00:00Z", "", null)).ToArray()
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                () => settings.Capture().Settings.Configuration.Modules.WriteEnabled), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(writeKey.Secret.Reveal())!;
        var ids = Enumerable.Range(1, 320).ToArray();
        var valid = JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, message_ids = ids });
        var deleted = await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool, valid, caller);
        Assert.False(deleted.IsError);
        Assert.Equal("deleted", deleted.Data!.Value.GetProperty("status").GetString());
        Assert.Equal(320, deleted.Data.Value.GetProperty("deleted_message_ids").GetArrayLength());
        Assert.Empty(deleted.Data.Value.GetProperty("uncertain_message_ids").EnumerateArray());
        Assert.Single(factory.BulkDeleteQueries);
        Assert.Equal(ids, factory.BulkDeleteQueries[0].MessageIds);

        var missing = JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11,
            message_ids = new[] { 1, 321 } });
        var missingResult = await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool, missing, caller);
        Assert.False(missingResult.IsError);
        Assert.Equal("not_deleted", missingResult.Data!.Value.GetProperty("status").GetString());
        Assert.Equal(new[] { 1, 321 }, missingResult.Data.Value.GetProperty("not_deleted_message_ids")
            .EnumerateArray().Select(item => item.GetInt32()).ToArray());
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool,
                """{"peer_type":"chat","peer_id":22,"message_ids":[1]}""", caller)).Error!.Code);
        Assert.True((await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool,
            """{"peer_type":"user","peer_id":11,"message_ids":[1,1]}""", caller)).IsError);
        Assert.True((await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool,
            JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11,
                message_ids = Enumerable.Range(1, 501).ToArray() }), caller)).IsError);
        Assert.Equal(2, factory.BulkDeleteQueries.Count);
        Assert.True(settings.SaveAndApply(settings.Desired with
        { Keys = [writeKey with { Scopes = [new(TelegramUserModule.ModuleId, Operation.Read)] }] }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool, valid, caller)).Error!.Code);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [writeKey] }).Success);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Modules = settings.Desired.Configuration.Modules with { WriteEnabled = false } }
        }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool, valid, caller)).Error!.Code);
        Assert.Equal(2, factory.BulkDeleteQueries.Count);
    }

    [Fact]
    public async Task Bulk_delete_reports_one_missing_and_deletes_three_existing_messages()
    {
        var settings = ModuleSettings(true, out _);
        var writeKey = SettingsService.GenerateKey(KeyRole.Client, "telegram-bulk-mixed",
            [new(TelegramUserModule.ModuleId, Operation.Read), new(TelegramUserModule.ModuleId, Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [writeKey],
            Configuration = settings.Desired.Configuration with
            {
                Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true },
                TelegramWriteAllowlist = [new("user", 11)]
            }
        }).Success);
        var factory = new FakeFactory
        {
            MessagesOverride = Enumerable.Range(1001, 4).Select(id =>
                new TelegramMessageSummary(id, "2026-10-25T00:00:00Z", "test", null)).ToArray()
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                () => settings.Capture().Settings.Configuration.Modules.WriteEnabled), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(writeKey.Secret.Reveal())!;
        var first = await registry.ExecuteAsync(TelegramUserModule.DeleteMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":1001}""", caller);
        Assert.Equal("deleted", first.Data!.Value.GetProperty("status").GetString());
        var batch = await registry.ExecuteAsync(TelegramUserModule.BulkDeleteMessagesTool,
            """{"peer_type":"user","peer_id":11,"message_ids":[1001,1002,1003,1004]}""", caller);
        Assert.False(batch.IsError);
        var data = batch.Data!.Value;
        Assert.Equal("partial", data.GetProperty("status").GetString());
        Assert.Equal(new[] { 1002, 1003, 1004 }, data.GetProperty("deleted_message_ids")
            .EnumerateArray().Select(item => item.GetInt32()).ToArray());
        Assert.Equal(new[] { 1001 }, data.GetProperty("not_deleted_message_ids")
            .EnumerateArray().Select(item => item.GetInt32()).ToArray());
        Assert.Empty(data.GetProperty("uncertain_message_ids").EnumerateArray());
        Assert.Empty(data.GetProperty("not_attempted_message_ids").EnumerateArray());
    }

    [Fact]
    public async Task Empty_read_allowlist_denies_every_peer_tool_without_telegram_io()
    {
        var settings = ModuleSettings(true, out var secret);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with { TelegramReadAllowlist = [] }
        }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist),
                f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        foreach (var (tool, args) in new[]
        {
            (TelegramUserModule.ListDialogsTool, "{}"),
            (TelegramUserModule.GetHistoryTool, """{"peer_type":"user","peer_id":11}"""),
            (TelegramUserModule.GetMessageTool, """{"peer_type":"user","peer_id":11,"message_id":103}"""),
            (TelegramUserModule.SearchMessagesTool, """{"peer_type":"user","peer_id":11,"query":"text"}""")
        })
            Assert.Equal(ToolErrorCode.FORBIDDEN,
                (await registry.ExecuteAsync(tool, args, caller)).Error!.Code);
        Assert.Empty(factory.ListQueries);
        Assert.Empty(factory.HistoryQueries);
        Assert.Empty(factory.MessageQueries);
        Assert.Empty(factory.SearchQueries);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).IsError);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller)).IsError);
    }

    [Fact]
    public async Task Read_allowlist_narrows_dialogs_and_updates_without_rebuilding_host()
    {
        var settings = ModuleSettings(true, out var secret);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            {
                TelegramReadAllowlist = [new("channel", 33)]
            }
        }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist),
                f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var dialogs = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            """{"limit":1}""", caller);
        Assert.False(dialogs.IsError);
        Assert.Equal(33, dialogs.Data!.Value.GetProperty("dialogs")[0].GetProperty("peer_id").GetInt64());
        Assert.Equal(1, dialogs.Data.Value.GetProperty("dialogs").GetArrayLength());
        Assert.True(factory.ListQueries.Count >= 3); // Earlier raw pages contain only denied peers.
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
                """{"peer_type":"user","peer_id":11}""", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
                """{"peer_type":"chat","peer_id":22,"message_id":103}""", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
                """{"peer_type":"user","peer_id":11,"query":"text"}""", caller)).Error!.Code);
        Assert.Empty(factory.HistoryQueries);
        Assert.Empty(factory.MessageQueries);
        Assert.Empty(factory.SearchQueries);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":33}""", caller)).IsError);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"channel","peer_id":33,"message_id":103}""", caller)).IsError);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"channel","peer_id":33,"query":"text"}""", caller)).IsError);

        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            {
                TelegramReadAllowlist = [new("user", 11)]
            }
        }).Success);
        var changed = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            """{"limit":1}""", caller);
        Assert.Equal(11, changed.Data!.Value.GetProperty("dialogs")[0].GetProperty("peer_id").GetInt64());
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
                """{"peer_type":"channel","peer_id":33}""", caller)).Error!.Code);
        Assert.DoesNotContain("access_hash", dialogs.Data.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Write_only_peer_appears_in_dialogs_but_cannot_be_read()
    {
        var settings = ModuleSettings(true, out _);
        var key = SettingsService.GenerateKey(KeyRole.Client, "telegram-grok",
            [new(TelegramUserModule.ModuleId, Operation.Read), new(TelegramUserModule.ModuleId, Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [key],
            Configuration = settings.Desired.Configuration with
            {
                Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true },
                TelegramReadAllowlist = [new("user", 11)],
                TelegramWriteAllowlist = [new("channel", 33)]
            }
        }).Success);
        await using var manager = new TelegramSessionManager(Store(), new FakeFactory());
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                () => settings.Capture().Settings.Configuration.Modules.WriteEnabled), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(key.Secret.Reveal())!;
        var dialogs = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller);
        Assert.False(dialogs.IsError);
        var ids = dialogs.Data!.Value.GetProperty("dialogs").EnumerateArray()
            .Select(item => item.GetProperty("peer_id").GetInt64()).ToArray();
        Assert.Contains(11, ids);
        Assert.Contains(33, ids);
        Assert.DoesNotContain(22, ids);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"channel","peer_id":33}""", caller)).Error!.Code);
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.SendMessageTool,
            """{"peer_type":"channel","peer_id":33,"text":"hello","idempotency_key":"write-only"}""", caller)).IsError);
    }
    [Fact]
    public async Task User_module_flag_controls_catalog_and_known_tools()
    {
        var settings = ModuleSettings(false, out var secret);
        await using var manager = new TelegramSessionManager(Store(), new FakeFactory());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.Empty(registry.ListTools(caller));
        var blocked = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller);
        Assert.Equal(ToolErrorCode.MODULE_DISABLED, blocked.Error!.Code);
        Assert.Equal(ToolErrorCode.MODULE_DISABLED,
            (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
                """{"peer_type":"user","peer_id":11}""", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.MODULE_DISABLED,
            (await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
                """{"peer_type":"user","peer_id":11,"message_id":103}""", caller)).Error!.Code);
        Assert.Equal(ModuleState.Disabled, Assert.Single(registry.GetStatus()).State);

        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with { Modules = new() { TelegramUser = true } }
        }).Success);
        await registry.RefreshAsync();
        Assert.Equal(new[] { TelegramUserModule.DownloadMediaTool, TelegramUserModule.ConnectionStatusTool, TelegramUserModule.GetHistoryTool,
            TelegramUserModule.GetMeTool, TelegramUserModule.GetMessageTool, TelegramUserModule.ListDialogsTool,
            TelegramUserModule.ListFoldersTool,
            TelegramUserModule.SearchMessagesTool },
            registry.ListTools(caller).Select(tool => tool.Name).ToArray());
        Assert.All(registry.ListTools(caller), tool => Assert.Equal(ToolAccess.Read, tool.Access));
        Assert.Equal(ModuleState.Ready, Assert.Single(registry.GetStatus()).State);
        var key = settings.Desired.Keys[0];
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [key with { Scopes = [] }] }).Success);
        Assert.Empty(registry.ListTools(caller));
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).Error!.Code);
    }

    [Fact]
    public async Task User_tools_report_needs_auth_then_connected_identity_without_phone()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var pending = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        Assert.False(pending.IsError);
        Assert.Equal("needs_auth", pending.Data!.Value.GetProperty("state").GetString());
        Assert.Equal(0, pending.Data.Value.GetProperty("queue_depth").GetInt32());
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
                """{"peer_type":"user","peer_id":11}""", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
                """{"peer_type":"user","peer_id":11,"message_id":103}""", caller)).Error!.Code);

        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        var connected = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        Assert.Equal("connected", connected.Data!.Value.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, connected.Data.Value.GetProperty("last_success_at").ValueKind);
        var me = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.False(me.IsError);
        Assert.Equal(123, me.Data!.Value.GetProperty("id").GetInt64());
        Assert.Equal("Synthetic User", me.Data.Value.GetProperty("display_name").GetString());
        Assert.False(me.Data.Value.GetProperty("is_bot").GetBoolean());
        var text = me.Data.Value.GetRawText() + connected.Data.Value.GetRawText();
        Assert.DoesNotContain("phone", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Settings().Phone.Reveal(), text);
        Assert.DoesNotContain(Settings().ApiHash.Reveal(), text);
        Assert.DoesNotContain(Marker, text);

        using var host = new global::McpHost.HostLifecycle();
        var snapshot = JsonSerializer.SerializeToElement(host.Snapshot(settings, registry, manager.Status));
        var hostUser = snapshot.GetProperty("modules").GetProperty("telegram_user");
        Assert.Equal("ready", hostUser.GetProperty("lifecycle").GetString());
        Assert.Equal("connected", hostUser.GetProperty("connection").GetString());

        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with { Modules = new() }
        }).Success);
        await registry.RefreshAsync();
        Assert.True(factory.Connection!.Disposed);
        Assert.True(Store().HasSession);
        using (var lease = Store().Acquire()) { Assert.NotNull(lease); }
        Assert.Equal(ToolErrorCode.MODULE_DISABLED,
            (await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller)).Error!.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task User_get_me_maps_gate_errors_without_raw_exception_text(bool flood)
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        factory.GetMeFailure = flood
            ? new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42)
            : new TimeoutException(Marker);
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var result = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(flood ? ToolErrorCode.RATE_LIMITED : ToolErrorCode.TIMEOUT, result.Error!.Code);
        Assert.True(result.Error.Retryable);
        var status = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        var serialized = JsonSerializer.Serialize(result) + status.Data!.Value.GetRawText();
        Assert.DoesNotContain(Marker, serialized);
        Assert.DoesNotContain(Settings().Phone.Reveal(), serialized);
        Assert.Equal(flood ? "FloodWait" : "Timeout", status.Data.Value.GetProperty("last_error_code").GetString());
    }
    [Fact]
    public async Task Revoked_get_me_returns_auth_required_and_removes_session()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        factory.GetMeFailure = new TelegramAuthenticationRequiredException();
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var result = await registry.ExecuteAsync(TelegramUserModule.GetMeTool, "{}", caller);
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED, result.Error!.Code);
        Assert.Equal("needs_auth", manager.Status.State);
        Assert.Equal(TelegramError.SessionRevoked, manager.Status.Error);
        Assert.False(Store().HasSession);
        Assert.True(factory.Connection!.Disposed);
    }
    [Fact]
    public async Task Dialogs_page_by_opaque_cursor_and_filter_folder_without_private_fields()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;

        var first = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, """{"limit":2}""", caller);
        Assert.False(first.IsError);
        var rows = first.Data!.Value.GetProperty("dialogs");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(11, rows[0].GetProperty("peer_id").GetInt64());
        Assert.Equal("user", rows[0].GetProperty("peer_type").GetString());
        Assert.Equal("Safe User", rows[0].GetProperty("title").GetString());
        Assert.Equal(2, rows[0].GetProperty("unread").GetInt32());
        Assert.Equal("chat", rows[1].GetProperty("peer_type").GetString());
        var cursor = first.Data.Value.GetProperty("next_cursor").GetString();
        Assert.True(Guid.TryParseExact(cursor, "N", out _));
        var second = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            JsonSerializer.Serialize(new { limit = 2, cursor }), caller);
        Assert.False(second.IsError);
        Assert.Equal(33, second.Data!.Value.GetProperty("dialogs")[0].GetProperty("peer_id").GetInt64());
        Assert.Equal("channel", second.Data.Value.GetProperty("dialogs")[0].GetProperty("peer_type").GetString());
        Assert.Equal(JsonValueKind.Null, second.Data.Value.GetProperty("next_cursor").ValueKind);
        var archived = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            """{"folder":"archived"}""", caller);
        Assert.False(archived.IsError);
        Assert.Equal(44, archived.Data!.Value.GetProperty("dialogs")[0].GetProperty("peer_id").GetInt64());
        Assert.Equal(1, factory.ListQueries[^1].FolderId);
        Assert.Equal(50, factory.ListQueries[^1].Limit);

        var text = first.Data.Value.GetRawText() + second.Data.Value.GetRawText() + archived.Data.Value.GetRawText();
        foreach (var excluded in new[] { "access_hash", "phone", "preview", "message", Marker,
            Settings().Phone.Reveal(), Settings().ApiHash.Reveal() })
            Assert.DoesNotContain(excluded, text, StringComparison.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
            Assert.Equal(new[] { "peer_id", "peer_type", "title", "unread" },
                row.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public async Task Dialogs_reject_invalid_arguments_and_unknown_cursor_safely()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        foreach (var args in new[] { """{"limit":0}""", """{"limit":101}""",
            """{"folder":"other"}""", """{"cursor":"invalid"}""", """{"limit":1,"limit":2}""",
            """{"extra":true}""" })
        {
            var result = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, args, caller);
            Assert.Equal(ProtocolErrorCode.InvalidParams, result.ProtocolError!.Code);
        }
        Assert.Empty(factory.ListQueries);
        var foreign = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool,
            """{"cursor":"00000000000000000000000000000001"}""", caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, foreign.Error!.Code);
        Assert.DoesNotContain(Marker, JsonSerializer.Serialize(foreign));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Dialogs_map_peer_flood_and_timeout_failures_to_safe_errors(int failureKind)
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        factory.ListDialogsFailure = failureKind switch
        {
            0 => new TelegramPeerUnavailableException(),
            1 => new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42),
            _ => new TimeoutException(Marker)
        };
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var result = await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller);
        Assert.Equal(failureKind switch
        {
            0 => ToolErrorCode.FORBIDDEN,
            1 => ToolErrorCode.RATE_LIMITED,
            _ => ToolErrorCode.TIMEOUT
        }, result.Error!.Code);
        var status = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        Assert.False(status.IsError);
        Assert.DoesNotContain(Marker, JsonSerializer.Serialize(result) + status.Data!.Value.GetRawText());
        Assert.DoesNotContain(Settings().Phone.Reveal(), status.Data.Value.GetRawText());
    }

    [Fact]
    public async Task Dialogs_use_the_session_managers_api_gate()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory { ListRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var listing = registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller);
        await factory.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = manager.ApiGate.ExecuteAsync(_ => Task.FromResult(7));
        await SpinWaitAsync(() => manager.Status.Gate.QueueDepth == 1);
        Assert.False(next.IsCompleted);
        factory.ListRelease.SetResult();
        Assert.False((await listing.WaitAsync(TimeSpan.FromSeconds(5))).IsError);
        Assert.Equal(7, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Value);
    }
    [Fact]
    public async Task History_and_get_message_return_safe_utc_text_and_media_metadata()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);

        var first = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"limit":2}""", caller);
        Assert.False(first.IsError);
        var rows = first.Data!.Value.GetProperty("messages");
        Assert.Equal(new[] { 103, 102 }, rows.EnumerateArray()
            .Select(row => row.GetProperty("id").GetInt32()).ToArray());
        Assert.Equal("Newest text", rows[0].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("media").ValueKind);
        Assert.Equal("document", rows[1].GetProperty("media").GetProperty("kind").GetString());
        Assert.Equal("safe.txt", rows[1].GetProperty("media").GetProperty("file_name").GetString());
        Assert.Equal("text/plain", rows[1].GetProperty("media").GetProperty("mime_type").GetString());
        Assert.Equal(12, rows[1].GetProperty("media").GetProperty("size").GetInt64());
        Assert.EndsWith("Z", rows[0].GetProperty("date").GetString());
        var cursor = first.Data.Value.GetProperty("next_cursor").GetString();
        Assert.True(Guid.TryParseExact(cursor, "N", out _));

        var second = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, limit = 2, cursor }), caller);
        Assert.False(second.IsError);
        Assert.Equal(new[] { 101, 100 }, second.Data!.Value.GetProperty("messages").EnumerateArray()
            .Select(row => row.GetProperty("id").GetInt32()).ToArray());
        Assert.Equal("photo", second.Data.Value.GetProperty("messages")[0]
            .GetProperty("media").GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, second.Data.Value.GetProperty("next_cursor").ValueKind);
        Assert.Equal(new TelegramPeer("user", 11), factory.HistoryQueries[^1].Peer);

        var one = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":102}""", caller);
        Assert.False(one.IsError);
        Assert.Equal(102, one.Data!.Value.GetProperty("id").GetInt32());
        Assert.Equal("Document text", one.Data.Value.GetProperty("text").GetString());
        Assert.Equal("document", one.Data.Value.GetProperty("media").GetProperty("kind").GetString());
        Assert.Equal(102, factory.MessageQueries[^1].MessageId);

        var serialized = first.Data.Value.GetRawText() + second.Data.Value.GetRawText() + one.Data.Value.GetRawText();
        foreach (var excluded in new[] { "access_hash", "file_reference", "phone", "binary", Marker,
            Settings().Phone.Reveal(), Settings().ApiHash.Reveal() })
            Assert.DoesNotContain(excluded, serialized, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("far", one.Data.Value.GetProperty("sender_policy").GetProperty("sender_role").GetString());
        Assert.False(one.Data.Value.GetProperty("sender_policy").GetProperty("is_instruction").GetBoolean());
        Assert.Equal(new[] { "id", "date", "text", "sender", "sender_policy", "outgoing", "post_author", "forwarded_from", "service_action", "media", "checklist" },
            one.Data.Value.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public async Task Message_author_fields_flow_through_history_get_and_search_with_matching_schemas()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory
        {
            MessagesOverride =
            [
                new(103, "2026-09-26T12:00:00Z", "author test", null, Sender: new("user", 42, "Alice")),
                new(102, "2026-09-25T12:00:00Z", "author test", null, Outgoing: true),
                new(101, "2026-09-24T12:00:00Z", "author test", null,
                    ForwardedFrom: new("channel", 55, "News"), PostAuthor: "Editor"),
                new(100, "2026-09-23T12:00:00Z", "author test", null,
                    ServiceAction: "MessageActionChatAddUser")
            ]
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        var module = new TelegramUserModule(manager,
            () => settings.Capture().Settings.Configuration.TelegramReadAllowlist);
        await using var registry = new ModuleRegistry(settings, [new(module, f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var history = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"limit":4}""", caller);
        Assert.False(history.IsError);
        var rows = history.Data!.Value.GetProperty("messages");
        Assert.Equal("Alice", rows[0].GetProperty("sender").GetProperty("display_name").GetString());
        Assert.True(rows[1].GetProperty("outgoing").GetBoolean());
        Assert.Equal("News", rows[2].GetProperty("forwarded_from").GetProperty("name").GetString());
        Assert.Equal("Editor", rows[2].GetProperty("post_author").GetString());
        Assert.Equal("MessageActionChatAddUser", rows[3].GetProperty("service_action").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("service_action").ValueKind);
        var one = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":103}""", caller);
        Assert.Equal(42, one.Data!.Value.GetProperty("sender").GetProperty("peer_id").GetInt64());
        var search = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"author test","limit":4}""", caller);
        Assert.Equal("MessageActionChatAddUser", search.Data!.Value.GetProperty("messages")[3]
            .GetProperty("service_action").GetString());
        foreach (var tool in module.Tools.Where(tool => tool.Name is TelegramUserModule.GetHistoryTool
            or TelegramUserModule.GetMessageTool or TelegramUserModule.SearchMessagesTool))
        {
            var schema = JsonDocument.Parse(tool.OutputSchema).RootElement;
            var message = tool.Name == TelegramUserModule.GetMessageTool ? schema :
                schema.GetProperty("properties").GetProperty("messages").GetProperty("items");
            var properties = message.GetProperty("properties");
            foreach (var name in new[] { "sender", "outgoing", "post_author", "forwarded_from", "service_action" })
                Assert.True(properties.TryGetProperty(name, out _));
        }
        Assert.DoesNotContain("access_hash", history.Data.Value.GetRawText());
    }

    [Theory]
    [InlineData(0, "not_deleted")]
    [InlineData(1, "deleted")]
    public void Delete_receipt_uses_affected_pts_count(int ptsCount, string expected)
        => Assert.Equal(expected, TelegramDeleteReceipt.StatusFromPtsCount(ptsCount));

    [Fact]
    public void Delete_and_error_schemas_describe_new_outcomes()
    {
        var module = new TelegramUserModule(null!);
        var single = JsonDocument.Parse(module.Tools.Single(tool => tool.Name == TelegramUserModule.DeleteMessageTool).OutputSchema);
        var bulk = JsonDocument.Parse(module.Tools.Single(tool => tool.Name == TelegramUserModule.BulkDeleteMessagesTool).OutputSchema);
        var error = JsonDocument.Parse(BusinessError.JsonSchema);
        Assert.Contains(single.RootElement.GetProperty("properties").GetProperty("status").GetProperty("enum")
            .EnumerateArray(), value => value.GetString() == "not_deleted");
        Assert.True(bulk.RootElement.GetProperty("properties").TryGetProperty("not_deleted_message_ids", out _));
        Assert.True(error.RootElement.GetProperty("properties").TryGetProperty("reason", out _));
        Assert.True(error.RootElement.GetProperty("properties").TryGetProperty("retry_after_seconds", out _));
    }

    [Theory]
    [InlineData(400, "MESSAGE_ID_INVALID", ToolErrorCode.NOT_FOUND, null, false, null)]
    [InlineData(403, "CHAT_ADMIN_REQUIRED", ToolErrorCode.FORBIDDEN, "CHAT_ADMIN_REQUIRED", false, null)]
    [InlineData(420, "FLOOD_WAIT_17", ToolErrorCode.RATE_LIMITED, null, true, 17)]
    public async Task Message_rpc_failures_have_distinct_public_errors(int rpcCode, string token,
        ToolErrorCode expected, string? reason, bool retryable, int? retryAfter)
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory { MessageFailure = new TL.RpcException(rpcCode, token) };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager,
                () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var result = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":103}""", caller);
        Assert.Equal(expected, result.Error!.Code);
        Assert.Equal(reason, result.Error.Reason);
        Assert.Equal(retryable, result.Error.Retryable);
        Assert.Equal(retryAfter, result.Error.RetryAfterSeconds);
        var policy = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":999,"message_id":103}""", caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, policy.Error!.Code);
        Assert.Equal("policy", policy.Error.Reason);
    }

    [Fact]
    public async Task History_date_bounds_and_invalid_arguments_are_enforced()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        foreach (var args in new[] { "{}", """{"peer_type":"other","peer_id":11}""",
            """{"peer_type":"user","peer_id":0}""", """{"peer_type":"user","peer_id":11,"limit":0}""",
            """{"peer_type":"user","peer_id":11,"limit":101}""",
            """{"peer_type":"user","peer_id":11,"cursor":"bad"}""",
            """{"peer_type":"user","peer_id":11,"min_date":"2026-09-25T12:00:00"}""",
            """{"peer_type":"user","peer_id":11,"min_date":"2026-09-27T00:00:00Z","max_date":"2026-09-25T00:00:00Z"}""",
            """{"peer_type":"user","peer_id":11,"extra":1}""" })
        {
            var result = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool, args, caller);
            Assert.Equal(ProtocolErrorCode.InvalidParams, result.ProtocolError!.Code);
        }
        foreach (var args in new[] { "{}", """{"peer_type":"user","peer_id":11}""",
            """{"peer_type":"user","peer_id":11,"message_id":0}""",
            """{"peer_type":"other","peer_id":11,"message_id":103}""",
            """{"peer_type":"user","peer_id":11,"message_id":103,"extra":1}""" })
        {
            var result = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool, args, caller);
            Assert.Equal(ProtocolErrorCode.InvalidParams, result.ProtocolError!.Code);
        }
        Assert.Empty(factory.HistoryQueries);
        Assert.Empty(factory.MessageQueries);

        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var bounded = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"min_date":"2026-09-25T00:00:00Z","max_date":"2026-09-26T23:00:00Z"}""",
            caller);
        Assert.False(bounded.IsError);
        Assert.Equal(new[] { 103, 102 }, bounded.Data!.Value.GetProperty("messages").EnumerateArray()
            .Select(row => row.GetProperty("id").GetInt32()).ToArray());
        Assert.NotNull(factory.HistoryQueries[^1].MinDate);
        Assert.NotNull(factory.HistoryQueries[^1].MaxDate);
    }

    [Fact]
    public async Task History_cursors_and_message_lookup_fail_closed_for_foreign_or_missing_data()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var first = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"limit":1}""", caller);
        var cursor = first.Data!.Value.GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        var foreign = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            JsonSerializer.Serialize(new { peer_type = "chat", peer_id = 22, cursor }), caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, foreign.Error!.Code);
        var unknown = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11,"cursor":"00000000000000000000000000000001"}""",
            caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, unknown.Error!.Code);        factory.ExpireHistoryCursors = true;
        var expired = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, cursor }), caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, expired.Error!.Code);
        var unknownPeer = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":999}""", caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, unknownPeer.Error!.Code);
        var missing = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":999}""", caller);
        Assert.Equal(ToolErrorCode.NOT_FOUND, missing.Error!.Code);
        var foreignMessage = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":999,"message_id":103}""", caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, foreignMessage.Error!.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task History_and_message_failures_map_without_secret_leakage(bool flood)
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var failure = flood ? (Exception)new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42)
            : new TimeoutException(Marker);
        factory.HistoryFailure = failure;
        factory.MessageFailure = failure;
        var history = await registry.ExecuteAsync(TelegramUserModule.GetHistoryTool,
            """{"peer_type":"user","peer_id":11}""", caller);
        var message = await registry.ExecuteAsync(TelegramUserModule.GetMessageTool,
            """{"peer_type":"user","peer_id":11,"message_id":103}""", caller);
        var expected = flood ? ToolErrorCode.RATE_LIMITED : ToolErrorCode.TIMEOUT;
        Assert.Equal(expected, history.Error!.Code);
        Assert.Equal(expected, message.Error!.Code);
        var status = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        var text = JsonSerializer.Serialize(history) + JsonSerializer.Serialize(message) +
            status.Data!.Value.GetRawText();
        Assert.DoesNotContain(Marker, text);
        Assert.DoesNotContain(Settings().Phone.Reveal(), text);
        Assert.Equal(flood ? "FloodWait" : "Timeout",
            status.Data.Value.GetProperty("last_error_code").GetString());
    }
    [Fact]
    public async Task Search_requires_auth_flag_scope_and_strict_arguments()
    {
        var settings = ModuleSettings(false, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        const string valid = """{"peer_type":"user","peer_id":11,"query":"text"}""";
        Assert.Equal(ToolErrorCode.MODULE_DISABLED,
            (await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool, valid, caller)).Error!.Code);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with { Modules = new() { TelegramUser = true } }
        }).Success);
        await registry.RefreshAsync();
        Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
            (await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool, valid, caller)).Error!.Code);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());

        foreach (var args in new[] { "{}", """{"peer_type":"user","peer_id":11}""",
            """{"peer_type":"user","peer_id":11,"query":"   "}""",
            """{"peer_type":"other","peer_id":11,"query":"text"}""",
            """{"peer_type":"user","peer_id":0,"query":"text"}""",
            """{"peer_type":"user","peer_id":11,"query":"text","limit":0}""",
            """{"peer_type":"user","peer_id":11,"query":"text","limit":101}""",
            """{"peer_type":"user","peer_id":11,"query":"text","cursor":"bad"}""",
            """{"peer_type":"user","peer_id":11,"query":"text","min_date":"2026-09-25T12:00:00"}""",
            """{"peer_type":"user","peer_id":11,"query":"text","min_date":"2026-09-27T00:00:00Z","max_date":"2026-09-25T00:00:00Z"}""",
            """{"peer_type":"user","peer_id":11,"query":"text","extra":true}""",
            """{"peer_type":"user","peer_id":11,"query":"text","query":"other"}""" })
        {
            var result = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool, args, caller);
            Assert.Equal(ProtocolErrorCode.InvalidParams, result.ProtocolError!.Code);
        }
        Assert.Empty(factory.SearchQueries);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Keys = [settings.Desired.Keys[0] with { Scopes = [] }]
        }).Success);
        Assert.Equal(ToolErrorCode.FORBIDDEN,
            (await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool, valid, caller)).Error!.Code);
    }

    [Fact]
    public async Task Search_resolves_peer_on_demand_and_reports_incomplete_explicitly()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        var initial = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"text"}""", caller);
        Assert.False(initial.IsError);
        Assert.NotEmpty(factory.ListQueries);

        var first = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":" text ","limit":1,"min_date":"2026-09-23T00:00:00Z","max_date":"2026-09-26T23:00:00Z"}""",
            caller);
        Assert.False(first.IsError);
        Assert.Equal(103, first.Data!.Value.GetProperty("messages")[0].GetProperty("id").GetInt32());
        Assert.False(first.Data.Value.GetProperty("incomplete").GetBoolean());
        Assert.Equal("text", factory.SearchQueries[^1].Query);
        Assert.Equal(new TelegramPeer("user", 11), factory.SearchQueries[^1].Peer);
        var cursor = first.Data.Value.GetProperty("next_cursor").GetString();
        Assert.True(Guid.TryParseExact(cursor, "N", out _));
        factory.SearchIncomplete = true;
        var second = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, query = "text",
                limit = 1, cursor, min_date = "2026-09-23T00:00:00Z",
                max_date = "2026-09-26T23:00:00Z" }), caller);
        Assert.False(second.IsError);
        Assert.Equal(102, second.Data!.Value.GetProperty("messages")[0].GetProperty("id").GetInt32());
        Assert.True(second.Data.Value.GetProperty("incomplete").GetBoolean());
        Assert.EndsWith("Z", second.Data.Value.GetProperty("messages")[0].GetProperty("date").GetString());
        Assert.Equal("safe.txt", second.Data.Value.GetProperty("messages")[0]
            .GetProperty("media").GetProperty("file_name").GetString());
        var text = first.Data.Value.GetRawText() + second.Data.Value.GetRawText();
        foreach (var excluded in new[] { "access_hash", Marker, Settings().Phone.Reveal(),
            Settings().ApiHash.Reveal() })
            Assert.DoesNotContain(excluded, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_cursor_binds_peer_query_and_dates_and_expires()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var first = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"text","limit":1,"min_date":"2026-09-23T00:00:00Z"}""",
            caller);
        var cursor = first.Data!.Value.GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        foreach (var args in new[]
        {
            new { peer_type = "chat", peer_id = 22, query = "text", cursor, min_date = "2026-09-23T00:00:00Z" },
            new { peer_type = "user", peer_id = 11, query = "other", cursor, min_date = "2026-09-23T00:00:00Z" },
            new { peer_type = "user", peer_id = 11, query = "text", cursor, min_date = "2026-09-24T00:00:00Z" }
        })
        {
            var result = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
                JsonSerializer.Serialize(args), caller);
            Assert.Equal(ToolErrorCode.FORBIDDEN, result.Error!.Code);
        }
        var foreign = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"text","cursor":"00000000000000000000000000000001"}""",
            caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, foreign.Error!.Code);
        factory.ExpireSearchCursors = true;
        var expired = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            JsonSerializer.Serialize(new { peer_type = "user", peer_id = 11, query = "text",
                cursor, min_date = "2026-09-23T00:00:00Z" }), caller);
        Assert.Equal(ToolErrorCode.FORBIDDEN, expired.Error!.Code);
    }

    [Fact]
    public async Task Search_uses_the_session_api_gate()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory { SearchRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        var searching = registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"text"}""", caller);
        await factory.SearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = manager.ApiGate.ExecuteAsync(_ => Task.FromResult(7));
        await SpinWaitAsync(() => manager.Status.Gate.QueueDepth == 1);
        Assert.False(next.IsCompleted);
        factory.SearchRelease.SetResult();
        Assert.False((await searching.WaitAsync(TimeSpan.FromSeconds(5))).IsError);
        Assert.Equal(7, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Value);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Search_maps_rate_timeout_and_revocation_without_secrets(int failureKind)
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist), f => f.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ListDialogsTool, "{}", caller)).IsError);
        factory.SearchFailure = failureKind switch
        {
            0 => new TL.RpcException(420, "FLOOD_WAIT_42 " + Marker, 42),
            1 => new TimeoutException(Marker),
            _ => new TelegramAuthenticationRequiredException()
        };
        var result = await registry.ExecuteAsync(TelegramUserModule.SearchMessagesTool,
            """{"peer_type":"user","peer_id":11,"query":"text"}""", caller);
        Assert.Equal(failureKind switch
        {
            0 => ToolErrorCode.RATE_LIMITED,
            1 => ToolErrorCode.TIMEOUT,
            _ => ToolErrorCode.AUTH_REQUIRED
        }, result.Error!.Code);
        var status = await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}", caller);
        var text = JsonSerializer.Serialize(result) + status.Data!.Value.GetRawText();
        Assert.DoesNotContain(Marker, text);
        Assert.DoesNotContain(Settings().Phone.Reveal(), text);
        Assert.DoesNotContain(Settings().ApiHash.Reveal(), text);
        if (failureKind == 2)
        {
            Assert.Equal("needs_auth", manager.Status.State);
            Assert.False(Store().HasSession);
        }
        else Assert.Equal(failureKind == 0 ? "FloodWait" : "Timeout",
            status.Data.Value.GetProperty("last_error_code").GetString());
    }

    private async Task SeedAsync()
    {
        await using var manager = new TelegramSessionManager(Store(), new FakeFactory());
        await manager.ConfigureAsync(Settings()); await manager.LoginAsync(new FakePrompt());
        Assert.Equal("connected", manager.Status.State);
    }
    private sealed class TestProtector : ISecretProtector
    {
        public bool FailProtect, FailUnprotect, FailSessionUnprotect;
        public byte[] Protect(byte[] plaintext) => FailProtect ? throw new CryptographicException(Marker) : plaintext.Select(b => (byte)(b ^ 0xA5)).ToArray();
        public byte[] Unprotect(byte[] ciphertext) => FailUnprotect || (FailSessionUnprotect && ciphertext.Length == Session.Length) ? throw new CryptographicException(Marker) : ciphertext.Select(b => (byte)(b ^ 0xA5)).ToArray();
    }
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
    private sealed class FakePrompt : ITelegramLoginPrompt
    {
        public List<TelegramPrompt> Requests { get; } = [];
        public Task<string> RequestAsync(TelegramPrompt prompt, CancellationToken cancellationToken)
        { Requests.Add(prompt); return Task.FromResult(Marker); }
    }
    private sealed class FakeFactory : ITelegramConnectionFactory
    {
        public long AccountId = 123;
        public int Calls;
        public byte[]? Initial;
        public Stream? Stream;
        public ITelegramLoginPrompt? Prompt;
        public Exception? Failure;
        public Exception? GetMeFailure;
        public bool DropOnGetMe;
        public Exception? ListDialogsFailure;
        public TelegramDialogSummary[]? MainDialogs;
        public TelegramBotPeer[] BotContacts = [];
        public Exception? HistoryFailure;
        public Exception? MessageFailure;
        public Exception? DownloadFailure;
        public Exception? DownloadPartialFailure;
        public byte[] DownloadBytes = "synthetic media"u8.ToArray();
        public long? DownloadDeclaredSize;
        public int DownloadCalls;
        public Exception? SearchFailure;
        public Exception? SendFailure;
        public bool SendOutcomeUnknown;
        public List<TelegramSendQuery> SendQueries { get; } = [];
        public List<TelegramDeleteMessageQuery> DeleteQueries { get; } = [];
        public List<TelegramBulkDeleteQuery> BulkDeleteQueries { get; } = [];
        public TelegramMessageSummary[]? MessagesOverride;
        public bool SearchIncomplete;
        public bool ExpireSearchCursors;
        public List<TelegramSearchQuery> SearchQueries { get; } = [];
        public TaskCompletionSource SearchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? SearchRelease;
        public bool ExpireHistoryCursors;
        public List<TelegramHistoryQuery> HistoryQueries { get; } = [];
        public List<TelegramGetMessageQuery> MessageQueries { get; } = [];
        public List<TelegramDialogQuery> ListQueries { get; } = [];
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? ListRelease;
        public bool WaitForCancellation;
        public Action? BeforeSave;
        public FakeConnection? Connection;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITelegramConnection Create(TelegramSettings settings, Stream session, ITelegramLoginPrompt? prompt, CancellationToken cancellationToken)
        {
            Calls++; Stream = session; Prompt = prompt;
            Initial = new byte[session.Length]; session.ReadExactly(Initial);
            return Connection = new FakeConnection(this);
        }
    }
    private sealed class FakeConnection(FakeFactory factory) : ITelegramConnection
    {
        public long AccountId => factory.AccountId;
        public bool IsConnected { get; private set; }
        public bool Disposed;
        public void Drop() => IsConnected = false;
        private readonly Dictionary<string, int> _dialogCursors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (TelegramPeer Peer, int Offset, DateTimeOffset? Min, DateTimeOffset? Max)> _historyCursors = new(StringComparer.Ordinal);
        private readonly HashSet<TelegramPeer> _knownPeers = [];
        private readonly HashSet<int> _deletedMessageIds = [];
        private readonly Dictionary<string, (TelegramPeer Peer, string Query, int Offset, DateTimeOffset? Min, DateTimeOffset? Max)> _searchCursors = new(StringComparer.Ordinal);
        public async Task LoginAsync(CancellationToken cancellationToken)
        {
            factory.Started.TrySetResult();
            if (factory.WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (factory.Failure is { } failure) throw failure;
            if (factory.Initial!.Length == 0)
            {
                Assert.NotNull(factory.Prompt);
                await factory.Prompt.RequestAsync(TelegramPrompt.VerificationCode, cancellationToken);
                await factory.Prompt.RequestAsync(TelegramPrompt.Password, cancellationToken);
            }
            factory.BeforeSave?.Invoke();
            try { factory.Stream!.Write(Session, 0, Session.Length); } catch (IOException) { } // Matches WTelegram's behavior.
            IsConnected = true;
        }
        public Task<TelegramUserProfile> GetMeAsync(CancellationToken cancellationToken)
        {
            if (factory.DropOnGetMe)
            {
                IsConnected = false;
                return Task.FromException<TelegramUserProfile>(new IOException(Marker));
            }
            return factory.GetMeFailure is { } failure ? Task.FromException<TelegramUserProfile>(failure)
                : Task.FromResult(new TelegramUserProfile(123, "synthetic_user", "Synthetic", "User", false, false));
        }
        public Task<IReadOnlyList<TelegramBotPeer>> ListBotContactsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TelegramBotPeer>>(factory.BotContacts);
        public Task<IReadOnlyList<TelegramFolderSummary>> ListFoldersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TelegramFolderSummary>>([new(0, "Main"), new(1, "Archived"),
                new(3, "People", new(new HashSet<TelegramPeer> { new("user", 11) }, new HashSet<TelegramPeer>(),
                    false, false, false, false, false, false, false, false))]);
        public async Task<TelegramDialogPage> ListDialogsAsync(TelegramDialogQuery query, CancellationToken cancellationToken)
        {
            factory.ListQueries.Add(query);
            factory.ListStarted.TrySetResult();
            if (factory.ListRelease is { } release) await release.Task.WaitAsync(cancellationToken);
            if (factory.ListDialogsFailure is { } failure) throw failure;
            var source = query.FolderId == 3
                ? new[] { new TelegramDialogSummary(11, "user", "Safe User", 2) }
                : query.FolderId == 0
                ? factory.MainDialogs ?? new[]
                {
                    new TelegramDialogSummary(11, "user", "Safe User", 2),
                    new TelegramDialogSummary(22, "chat", "Safe Chat", 0),
                    new TelegramDialogSummary(33, "channel", "Safe Channel", 5)
                }
                : new[] { new TelegramDialogSummary(44, "channel", "Archived Channel", 1) };
            var offset = 0;
            if (query.Cursor is not null && !_dialogCursors.TryGetValue(query.Cursor, out offset))
                throw new TelegramPeerUnavailableException();
            var rows = source.Skip(offset).Take(query.Limit).Select(d => d with
            {
                FolderState = new(new(d.PeerType, d.PeerId), false, false, d.PeerId is 22 or 33,
                    d.PeerId == 44, false, d.Unread == 0, query.FolderId == 1)
            }).ToArray();
            foreach (var row in rows) _knownPeers.Add(new(row.PeerType, row.PeerId));
            string? next = null;
            if (offset + rows.Length < source.Length)
            {
                next = Guid.NewGuid().ToString("N");
                _dialogCursors[next] = offset + rows.Length;
            }
            return new TelegramDialogPage(rows, next);
        }        private static readonly TelegramMessageSummary[] Messages =
        [
            new(103, "2026-09-26T12:00:00.0000000Z", "Newest text", null),
            new(102, "2026-09-25T12:00:00.0000000Z", "Document text",
                new("document", "safe.txt", "text/plain", 12)),
            new(101, "2026-09-24T12:00:00.0000000Z", "", new("photo", null, null, null)),
            new(100, "2026-09-23T12:00:00.0000000Z", "Oldest text", null)
        ];
        public async Task<TelegramMessagePage> GetHistoryAsync(TelegramHistoryQuery query, CancellationToken cancellationToken)
        {
            factory.HistoryQueries.Add(query);
            if (factory.HistoryFailure is { } failure) throw failure;
            await EnsurePeerAsync(query.Peer, cancellationToken);
            var source = (factory.MessagesOverride ?? Messages).Where(message =>
            {
                var date = DateTimeOffset.Parse(message.Date);
                return (query.MinDate is null || date >= query.MinDate) &&
                    (query.MaxDate is null || date <= query.MaxDate);
            }).ToArray();
            var offset = 0;
            if (query.Cursor is not null)
            {
                if (factory.ExpireHistoryCursors ||
                    !_historyCursors.TryGetValue(query.Cursor, out var saved) ||
                    saved.Peer != query.Peer || saved.Min != query.MinDate || saved.Max != query.MaxDate)
                    throw new TelegramPeerUnavailableException();
                offset = saved.Offset;
            }
            var rows = source.Skip(offset).Take(query.Limit).ToArray();
            string? next = null;
            if (offset + rows.Length < source.Length)
            {
                next = Guid.NewGuid().ToString("N");
                _historyCursors[next] = (query.Peer, offset + rows.Length, query.MinDate, query.MaxDate);
            }
            return new TelegramMessagePage(rows, next);
        }
        public async Task<TelegramMessageSummary> GetMessageAsync(TelegramGetMessageQuery query,
            CancellationToken cancellationToken)
        {
            factory.MessageQueries.Add(query);
            if (factory.MessageFailure is { } failure) throw failure;
            await EnsurePeerAsync(query.Peer, cancellationToken);
            return (factory.MessagesOverride ?? Messages).FirstOrDefault(message =>
                message.Id == query.MessageId && !_deletedMessageIds.Contains(message.Id))
                ?? throw new TelegramMessageNotFoundException();
        }
        public async Task<TelegramDownloadedMedia> DownloadMediaAsync(TelegramDownloadMediaQuery query,
            Stream? output, long maxBytes, CancellationToken cancellationToken)
        {
            if (factory.DownloadFailure is { } failure) throw failure;
            var message = await GetMessageAsync(new(query.Peer, query.MessageId), cancellationToken);
            if (message.Media is null) throw new TelegramMessageNotFoundException();
            if (message.Media.Kind is not ("photo" or "document"))
                throw new TelegramMediaUnavailableException();
            if ((factory.DownloadDeclaredSize ?? message.Media.Size) > maxBytes)
                throw new TelegramMediaTooLargeException();
            if (output is null) return new(message.Media.Kind, message.Media.FileName,
                message.Media.MimeType, factory.DownloadDeclaredSize ?? message.Media.Size ?? 0);
            factory.DownloadCalls++;
            var data = factory.DownloadBytes;
            if (factory.DownloadPartialFailure is { } partial)
            {
                await output.WriteAsync(data.AsMemory(0, Math.Min(data.Length, 2)), cancellationToken);
                throw partial;
            }
            if (data.Length > maxBytes) throw new TelegramMediaTooLargeException();
            await output.WriteAsync(data, cancellationToken);
            return new(message.Media.Kind, message.Media.FileName, message.Media.MimeType, data.Length);
        }
        public async Task<TelegramSearchPage> SearchMessagesAsync(TelegramSearchQuery query,
            CancellationToken cancellationToken)
        {
            factory.SearchQueries.Add(query);
            factory.SearchStarted.TrySetResult();
            if (factory.SearchRelease is { } release) await release.Task.WaitAsync(cancellationToken);
            if (factory.SearchFailure is { } failure) throw failure;
            await EnsurePeerAsync(query.Peer, cancellationToken);
            var source = (factory.MessagesOverride ?? Messages).Where(message =>
            {
                var date = DateTimeOffset.Parse(message.Date);
                return message.Text.Contains(query.Query, StringComparison.OrdinalIgnoreCase) &&
                    (query.MinDate is null || date >= query.MinDate) &&
                    (query.MaxDate is null || date <= query.MaxDate);
            }).ToArray();
            var offset = 0;
            if (query.Cursor is not null)
            {
                if (factory.ExpireSearchCursors ||
                    !_searchCursors.TryGetValue(query.Cursor, out var saved) ||
                    saved.Peer != query.Peer || saved.Query != query.Query ||
                    saved.Min != query.MinDate || saved.Max != query.MaxDate)
                    throw new TelegramPeerUnavailableException();
                offset = saved.Offset;
            }
            var rows = source.Skip(offset).Take(query.Limit).ToArray();
            string? next = null;
            if (offset + rows.Length < source.Length)
            {
                next = Guid.NewGuid().ToString("N");
                _searchCursors[next] = (query.Peer, query.Query, offset + rows.Length,
                    query.MinDate, query.MaxDate);
            }
            return new TelegramSearchPage(rows, next, factory.SearchIncomplete);
        }
        public Task<TelegramSendReceipt> SendMessageAsync(TelegramSendQuery query, CancellationToken cancellationToken)
        {
            factory.SendQueries.Add(query);
            if (!_knownPeers.Contains(query.Peer)) throw new TelegramPeerUnavailableException();
            if (factory.SendFailure is { } failure) throw failure;
            if (factory.SendOutcomeUnknown) return Task.FromResult(new TelegramSendReceipt(query.OperationId(123), null, "OUTCOME_UNKNOWN"));
            return Task.FromResult(new TelegramSendReceipt(query.IdempotencyKey, 104, "sent"));
        }
        public async Task<TelegramDeleteReceipt> DeleteMessageAsync(TelegramDeleteMessageQuery query,
            CancellationToken cancellationToken)
        {
            await EnsurePeerAsync(query.Peer, cancellationToken);
            if ((factory.MessagesOverride ?? Messages).All(message => message.Id != query.MessageId) ||
                !_deletedMessageIds.Add(query.MessageId))
                return new(query.MessageId, "not_deleted");
            factory.DeleteQueries.Add(query);
            return new(query.MessageId, "deleted");
        }
        public async Task<TelegramBulkDeleteReceipt> BulkDeleteMessagesAsync(TelegramBulkDeleteQuery query,
            CancellationToken cancellationToken)
        {
            await EnsurePeerAsync(query.Peer, cancellationToken);
            var available = (factory.MessagesOverride ?? Messages).Select(message => message.Id).ToHashSet();
            var deleted = query.MessageIds.Where(id => available.Contains(id) && _deletedMessageIds.Add(id)).ToArray();
            var missing = query.MessageIds.Except(deleted).ToArray();
            factory.BulkDeleteQueries.Add(query);
            return new(deleted.Length == 0 ? "not_deleted" : missing.Length == 0 ? "deleted" : "partial",
                deleted, [], [], missing);
        }
        private async Task EnsurePeerAsync(TelegramPeer peer, CancellationToken cancellationToken)
        {
            if (_knownPeers.Contains(peer)) return;
            foreach (var folder in new[] { 0, 1 })
            {
                string? cursor = null;
                do
                {
                    var page = await ListDialogsAsync(new(99, cursor, folder), cancellationToken);
                    cursor = page.NextCursor;
                } while (cursor is not null);
            }
            if (!_knownPeers.Contains(peer)) throw new TelegramPeerUnavailableException();
        }
        public ValueTask DisposeAsync() { Disposed = true; IsConnected = false; return ValueTask.CompletedTask; }
    }
    public void Dispose()
    {
        var target = Path.GetFullPath(_path);
        var root = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (target.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("P2A-tests-", StringComparison.Ordinal) && Directory.Exists(target))
            Directory.Delete(target, true);
    }
}
