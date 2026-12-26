using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.HostControl;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed class HostControlTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "McpHost-P1H-" + Guid.NewGuid().ToString("N"));
    private static readonly StatusResult Offline = new(null, ControlFailure.Unreachable);
    private static HostStatus Ready(int pid = 42, int port = 17841) => new(new("ready", pid, 12.5), true, true,
        new(port, true, "listening"), new[] { "demo", "telegram_user", "telegram_bot", "bridge" }
        .ToImmutableDictionary(n => n, n => new HostModule(false, n == "bridge" ? "not_installed" : "disabled", "not_connected")));
    private static string Json(HostStatus? status = null) => JsonSerializer.Serialize(status ?? Ready(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
    private SettingsStore Store(bool withOperator = true, bool withApplication = true)
    {
        var keys = ImmutableArray.CreateBuilder<ApiKey>();
        if (withApplication) keys.Add(SettingsService.GenerateKey(KeyRole.SharedApplication));
        if (withOperator) keys.Add(SettingsService.GenerateKey(KeyRole.Operator));
        var store = new SettingsStore(_path);
        Assert.True(store.Save(new AppSettings { Keys = keys.ToImmutable() }).Success);
        return store;
    }
    private static SettingsService Service(SettingsStore store) { var s = new SettingsService(store); Assert.True(s.Reload().Success); return s; }

    [Fact]
    public async Task In_process_host_uses_the_tray_pid_and_stops_without_disposing_telegram()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var store = new SettingsStore(_path);
        Assert.True(store.Save(new AppSettings { Configuration = new() { Host = new() { Port = port } } }).Success);
        await using var telegram = new TelegramSessionManager(new TelegramStore());
        using var controller = new HostController(store, new InProcessHostRunner(telegram));
        try
        {
            await controller.StartHostAsync();
            Assert.Equal(TrayHostState.Ready, controller.State);
            Assert.Equal(Environment.ProcessId, controller.OwnedProcessId);
            await controller.StopHostAsync();
            Assert.Equal(TrayHostState.Stopped, controller.State);
            Assert.Equal("needs_auth", telegram.Status.State);
        }
        finally
        {
            if (controller.State == TrayHostState.Ready) await controller.StopHostAsync();
        }
    }
    private static HostController Controller(SettingsStore store, FakeRunner runner, FakeClient client) => new(store, runner,
        (_, _) => client, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(1));

    [Fact]
    public void Parses_snake_case_status_and_independent_modules()
    {
        var status = HostStatus.Parse(Encoding.UTF8.GetBytes(Json()));
        Assert.NotNull(status); Assert.Equal(12.5, status.Host.UptimeSeconds);
        Assert.Equal(42, status.Host.Pid); Assert.True(status.Readiness); Assert.Equal(17841, status.Port.Configured);
        Assert.Equal("not_installed", status.Modules["bridge"].Lifecycle);
        Assert.Equal("disabled", status.Modules["telegram_user"].Lifecycle);
        Assert.Equal("disabled", status.Modules["telegram_bot"].Lifecycle);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not-json")]
    public void Rejects_malformed_or_incomplete_status(string json) => Assert.Null(HostStatus.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Unknown_module_text_cannot_reach_the_ui()
    {
        var marker = "SYNTHETIC_SECRET_DO_NOT_DISPLAY";
        var status = Ready() with { Modules = Ready().Modules.SetItem("demo", new(true, marker, marker)) };
        var parsed = HostStatus.Parse(Encoding.UTF8.GetBytes(Json(status)));
        Assert.NotNull(parsed);
        Assert.False(JsonSerializer.Serialize(parsed).Contains(marker, StringComparison.Ordinal));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_accepts_either_role_but_stop_never_uses_application_key(bool withOperator)
    {
        var service = Service(Store(withOperator));
        var methods = new List<string>();
        using var handler = new Handler(request =>
        {
            var admin = request.RequestUri!.AbsolutePath == "/admin/stop";
            methods.Add(request.Method + " " + request.RequestUri.AbsolutePath);
            Assert.Equal("127.0.0.1", request.RequestUri.Host);
            var role = withOperator ? KeyRole.Operator : KeyRole.SharedApplication;
            Assert.True(service.Current.Keys.Single(k => k.Role == role).Secret.Matches(request.Headers.Authorization?.Parameter));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return new(admin ? HttpStatusCode.Accepted : HttpStatusCode.OK) { Content = new StringContent(Json()) };
        });
        using var client = new HostControlClient(service, 17841, handler);
        Assert.NotNull((await client.GetStatusAsync()).Status);
        Assert.Equal(withOperator ? ControlFailure.None : ControlFailure.MissingKey, await client.StopAsync());
        Assert.Equal(withOperator ? new[] { "GET /status", "POST /admin/stop" } : new[] { "GET /status" }, methods);
    }
    [Theory]
    [InlineData(401, ControlFailure.Unauthorized)]
    [InlineData(403, ControlFailure.Unauthorized)]
    [InlineData(302, ControlFailure.InvalidResponse)]
    [InlineData(500, ControlFailure.InvalidResponse)]
    public async Task Client_reports_safe_http_failures(int code, ControlFailure expected)
    {
        using var client = new HostControlClient(Service(Store()), 17841, new Handler(_ => new((HttpStatusCode)code)));
        Assert.Equal(expected, (await client.GetStatusAsync()).Failure);
    }
    [Fact]
    public async Task Client_rejects_oversized_body_and_mismatched_port()
    {
        var service = Service(Store());
        using var oversized = new HostControlClient(service, 17841, new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 262145)) }));
        Assert.Equal(ControlFailure.InvalidResponse, (await oversized.GetStatusAsync()).Failure);
        using var wrongPort = new HostControlClient(service, 17841, new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Json(Ready(port: 17842))) }));
        Assert.Equal(ControlFailure.InvalidResponse, (await wrongPort.GetStatusAsync()).Failure);
    }
    [Fact]
    public async Task Starts_waits_for_own_pid_and_stops_via_operator_api()
    {
        var runner = new FakeRunner();
        var remote = new FakeClient();
        remote.Read = () => runner.Starts == 0 ? Offline : new(Ready(runner.Process.Id), ControlFailure.None);
        remote.Stop = () => { runner.Process.Exited = true; return ControlFailure.None; };
        using var controller = Controller(Store(), runner, remote);
        var states = new List<TrayHostState>(); controller.Changed += () => states.Add(controller.State);
        await controller.StartHostAsync();
        Assert.Equal(TrayHostState.Ready, controller.State); Assert.False(controller.CanStart);
        Assert.Equal(_path, runner.ConfigurationDirectory);
        await controller.StopHostAsync();
        Assert.Equal(TrayHostState.Stopped, controller.State); Assert.True(controller.CanStart);
        Assert.Contains(TrayHostState.Starting, states); Assert.Contains(TrayHostState.Stopping, states);
        Assert.Equal(1, remote.Stops);
    }
    [Fact]
    public async Task Start_clicked_during_status_poll_runs_once_after_poll()
    {
        var runner = new FakeRunner();
        var pollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePoll = new TaskCompletionSource<StatusResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new FakeClient();
        remote.ReadAsync = _ =>
        {
            if (runner.Starts == 0 && !releasePoll.Task.IsCompleted)
            {
                pollEntered.TrySetResult();
                return releasePoll.Task;
            }
            return Task.FromResult(runner.Starts == 0 ? Offline : new StatusResult(Ready(), ControlFailure.None));
        };
        using var controller = Controller(Store(), runner, remote);
        var poll = controller.PollAsync();
        await pollEntered.Task;
        var start = controller.StartHostAsync();
        Assert.False(start.IsCompleted);
        Assert.False(controller.CanStart);
        await controller.StartHostAsync();
        releasePoll.SetResult(Offline);
        await Task.WhenAll(poll, start);
        Assert.Equal(1, runner.Starts);
        Assert.Equal(TrayHostState.Ready, controller.State);
    }
    [Fact]
    public async Task Already_ready_and_duplicate_start_never_spawn_a_second_host()
    {
        var runner = new FakeRunner(); var remote = new FakeClient { Read = () => new(Ready(), ControlFailure.None) };
        using var controller = Controller(Store(), runner, remote);
        await controller.StartHostAsync(); await controller.StartHostAsync();
        Assert.Equal(0, runner.Starts); Assert.Equal(TrayHostState.Ready, controller.State);
    }
    [Fact]
    public async Task Concurrent_start_is_ignored_and_stop_can_interrupt_startup()
    {
        var runner = new FakeRunner(); var remote = new FakeClient();
        remote.Stop = () => { runner.Process.Exited = true; return ControlFailure.None; };
        using var controller = Controller(Store(), runner, remote);
        var start = controller.StartHostAsync();
        await controller.StartHostAsync();
        Assert.Equal(1, runner.Starts); Assert.True(controller.CanStop);
        await controller.StopHostAsync(); await start;
        Assert.Equal(TrayHostState.Stopped, controller.State); Assert.Equal(1, remote.Stops);
    }
    [Theory]
    [InlineData(ControlFailure.Unauthorized)]
    [InlineData(ControlFailure.Timeout)]
    [InlineData(ControlFailure.InvalidResponse)]
    public async Task Uncertain_endpoint_does_not_trigger_start(ControlFailure failure)
    {
        var runner = new FakeRunner(); var remote = new FakeClient { Read = () => new(null, failure) };
        using var controller = Controller(Store(), runner, remote);
        await controller.StartHostAsync(); Assert.Equal(0, runner.Starts);
    }
    [Fact]
    public async Task Missing_keys_are_generated_on_start_and_missing_executable_is_visible()
    {
        var runner = new FakeRunner(); var remote = new FakeClient();
        remote.Read = () => runner.Starts == 0 ? Offline : new(Ready(runner.Process.Id), ControlFailure.None);
        using (var controller = Controller(Store(withApplication: false, withOperator: false), runner, remote))
        {
            await controller.StartHostAsync();
            Assert.Equal(1, runner.Starts);
            Assert.Equal(TrayHostState.Ready, controller.State);
            Assert.True(controller.Settings.CanStartListener);
            Assert.Contains(controller.Settings.Current.Keys, k => k.Role == KeyRole.Operator);
            Assert.Contains(controller.Settings.Current.Keys, k => k.Role == KeyRole.SharedApplication);
        }
        runner = new FakeRunner { Missing = true };
        using var missing = Controller(Store(), runner, new FakeClient());
        await missing.StartHostAsync(); Assert.Contains("executable not found", missing.Message);
    }
    [Fact]
    public async Task Missing_key_status_is_not_reported_as_unreachable()
    {
        var remote = new FakeClient { Read = () => new(null, ControlFailure.MissingKey) };
        using var controller = Controller(Store(withApplication: false, withOperator: false), new FakeRunner(), remote);
        await controller.PollAsync();
        Assert.Equal(TrayHostState.Stopped, controller.State);
        Assert.DoesNotContain("unreachable", controller.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("key", controller.Message, StringComparison.OrdinalIgnoreCase);
    }
    [Theory]
    [InlineData("Another host instance already owns this settings configuration.", "Another host instance")]
    [InlineData("The configured loopback port is occupied or unavailable.", "configured port")]
    [InlineData("Settings could not be loaded", "settings could not")]
    public async Task Early_exit_exposes_only_fixed_safe_diagnostic(string diagnostic, string expected)
    {
        var runner = new FakeRunner(); runner.Process.Exited = true;
        runner.Process.FailureMessage = HostProcessRunner.SafeFailure(diagnostic + " SYNTHETIC_SECRET_MARKER");
        using var controller = Controller(Store(), runner, new());
        await controller.StartHostAsync(); Assert.Equal(TrayHostState.Faulted, controller.State);
        Assert.Contains(expected, controller.Message);
        Assert.False(controller.Message.Contains("SYNTHETIC_SECRET_MARKER", StringComparison.Ordinal));
    }
    [Fact]
    public async Task Readiness_timeout_keeps_child_tracked_and_does_not_allow_second_start()
    {
        var runner = new FakeRunner(); using var controller = Controller(Store(), runner, new());
        await controller.StartHostAsync(); Assert.Contains("Timed out", controller.Message);
        Assert.Equal(runner.Process.Id, controller.OwnedProcessId); Assert.False(controller.CanStart);
        Assert.True(controller.CanStop); await controller.StartHostAsync(); Assert.Equal(1, runner.Starts);
    }
    [Fact]
    public async Task Restart_waits_for_stop_and_uses_new_persisted_port()
    {
        var runner = new FakeRunner(); var remote = new FakeClient(); var store = Store();
        remote.Read = () => runner.Starts == 0 || runner.Process.Exited ? Offline : new(Ready(runner.Process.Id, runner.Starts == 1 ? 17841 : 17842), ControlFailure.None);
        remote.Stop = () => { runner.Process.Exited = true; runner.ReplaceOnStart = true; return ControlFailure.None; };
        using var controller = Controller(store, runner, remote);
        await controller.StartHostAsync();
        var settings = Service(store); Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = new() { Host = new() { Port = 17842 } } }).Success);
        await controller.PollAsync(); Assert.Equal(17842, controller.ConfiguredPort); Assert.Equal(17841, controller.ActivePort);
        await controller.RestartHostAsync(); Assert.Equal(2, runner.Starts); Assert.Equal(1, remote.Stops);
        Assert.Equal(TrayHostState.Ready, controller.State); Assert.Equal(17842, controller.ActivePort);
    }
    [Fact]
    public async Task Shutdown_timeout_cancels_restart_and_does_not_dispose_running_child()
    {
        var runner = new FakeRunner(); var remote = new FakeClient();
        remote.Read = () => runner.Starts == 0 ? Offline : new(Ready(), ControlFailure.None);
        using var controller = Controller(Store(), runner, remote);
        await controller.StartHostAsync(); await controller.RestartHostAsync();
        Assert.Equal(1, runner.Starts); Assert.Contains("Restart was cancelled", controller.Message);
        Assert.False(runner.Process.Disposed); Assert.False(controller.CanStart);
    }
    [Fact]
    public async Task Can_stop_external_host_and_exit_tray_never_sends_stop()
    {
        var runner = new FakeRunner(); bool stopped = false;
        var remote = new FakeClient { Read = () => stopped ? Offline : new(Ready(), ControlFailure.None), Stop = () => { stopped = true; return ControlFailure.None; } };
        var controller = Controller(Store(), runner, remote);
        await controller.PollAsync(); await controller.StopHostAsync(); Assert.Equal(TrayHostState.Stopped, controller.State);
        Assert.Equal(0, runner.Starts); Assert.Equal(1, remote.Stops);
        controller.Dispose(); Assert.Equal(1, remote.Stops);
        var ownedRemote = new FakeClient(); ownedRemote.Read = () => runner.Starts == 0 ? Offline : new(Ready(), ControlFailure.None);
        var owned = Controller(Store(), runner, ownedRemote); await owned.StartHostAsync(); owned.Dispose();
        Assert.Equal(0, ownedRemote.Stops); Assert.False(runner.Process.Exited); Assert.True(runner.Process.Disposed);
    }
    [Fact]
    public async Task Poll_detects_owned_exit_or_connection_failure_without_spawning()
    {
        var runner = new FakeRunner(); var remote = new FakeClient();
        remote.Read = () => runner.Starts == 0 || runner.Process.Exited ? Offline : new(Ready(), ControlFailure.None);
        using var controller = Controller(Store(), runner, remote); await controller.StartHostAsync();
        runner.Process.Exited = true; await controller.PollAsync(); Assert.Equal(TrayHostState.Stopped, controller.State);
        Assert.Equal(1, runner.Starts); Assert.True(controller.CanStart);
    }
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 10)]
    public void Polling_interval_depends_on_visibility(bool visible, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), HostController.PollInterval(visible));

    [Fact]
    public void Discovery_checks_publish_and_matching_development_layout()
    {
        var tray = Path.Combine(_path, "McpHost.Tray", "bin", "Release", "net10.0-windows"); Directory.CreateDirectory(tray);
        Assert.Null(HostProcessRunner.Discover(tray));
        File.WriteAllText(Path.Combine(_path, "McpHost.slnx"), "");
        var host = Path.Combine(_path, "McpHost", "bin", "Release", "net10.0"); Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "McpHost.dll"), ""); File.WriteAllText(Path.Combine(host, "McpHost.runtimeconfig.json"), "{}");
        Assert.Equal(Path.Combine(host, "McpHost.dll"), HostProcessRunner.Discover(tray));
        var publish = Path.Combine(tray, "host"); Directory.CreateDirectory(publish);
        foreach (var name in new[] { "McpHost.exe", "McpHost.dll", "McpHost.runtimeconfig.json" }) File.WriteAllText(Path.Combine(publish, name), "");
        Assert.Equal(Path.Combine(publish, "McpHost.exe"), HostProcessRunner.Discover(tray));
    }
    [Fact]
    public async Task Real_process_starts_restarts_and_survives_tray_disposal_until_explicit_stop()
    {
        var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var store = Store(); var settings = Service(store);
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = new() { Host = new() { Port = port } } }).Success);
        var runner = new RecordingRunner(new HostProcessRunner(AppContext.BaseDirectory));
        var controller = new HostController(store, runner);
        using var client = new HostControlClient(Service(store), port);
        try
        {
            await controller.StartHostAsync();
            Assert.True(controller.State == TrayHostState.Ready, controller.Message);
            Assert.Equal(port, controller.Status!.Port.Configured);
            var first = controller.OwnedProcessId;
            await controller.RestartHostAsync();
            Assert.True(controller.State == TrayHostState.Ready, controller.Message);
            Assert.NotEqual(first, controller.OwnedProcessId);
            Assert.Equal(2, runner.Children.Count);
            controller.Dispose();
            Assert.True((await client.GetStatusAsync()).Status?.Readiness);
            Assert.Equal(ControlFailure.None, await client.StopAsync());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            while ((await client.GetStatusAsync(deadline.Token)).Failure != ControlFailure.Unreachable) await Task.Delay(50, deadline.Token);
        }
        finally
        {
            // Explicit operator stop cleans up only this synthetic configuration, even if an assertion fails.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                while ((await client.GetStatusAsync(deadline.Token)).Failure != ControlFailure.Unreachable)
                { await client.StopAsync(deadline.Token); await Task.Delay(100, deadline.Token); }
            }
            catch (OperationCanceledException) { }
            controller.Dispose();
        }
    }
    private sealed class RecordingRunner(IHostProcessRunner inner) : IHostProcessRunner
    {
        public List<int> Children { get; } = [];
        public IHostProcess? Start(string? directory)
        { var child = inner.Start(directory); if (child is not null) Children.Add(child.Id); return child; }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request)); }
    private sealed class FakeClient : IHostControlClient
    {
        public Func<StatusResult> Read = () => Offline;
        public Func<CancellationToken, Task<StatusResult>>? ReadAsync;
        public Func<ControlFailure> Stop = () => ControlFailure.None;
        public int Stops;
        public Task<StatusResult> GetStatusAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return ReadAsync?.Invoke(token) ?? Task.FromResult(Read()); }
        public Task<ControlFailure> StopAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); Stops++; return Task.FromResult(Stop()); }
        public void Dispose() { }
    }
    private sealed class FakeRunner : IHostProcessRunner
    {
        public int Starts; public bool Missing, ReplaceOnStart; public string? ConfigurationDirectory;
        public FakeProcess Process = new();
        public IHostProcess? Start(string? directory)
        { Starts++; ConfigurationDirectory = directory; if (ReplaceOnStart) Process = new(); return Missing ? null : Process; }
    }
    private sealed class FakeProcess : IHostProcess
    {
        public int Id => 42; public bool Exited, Disposed; public bool HasExited => Exited;
        public string FailureMessage { get; set; } = "The host exited before becoming ready.";
        public void Dispose() => Disposed = true;
    }
    public void Dispose()
    {
        var target = Path.GetFullPath(_path);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1H-", StringComparison.Ordinal) && Directory.Exists(target)) Directory.Delete(target, true);
    }
}

