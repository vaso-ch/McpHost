using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace McpHost.Tests;

public sealed class HostManagementTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"synthetic-management","version":"1"}}}""";
    private const string List = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_is_fast_independent_safe_and_accepts_app_or_operator(bool admin)
    {
        await using var host = await Fixture.Start(demo: false);
        var timer = Stopwatch.StartNew();
        using var response = await host.Send(HttpMethod.Get, "/status", admin ? host.Operator : host.Key, modify: r =>
        {
            r.Headers.Add("Mcp-Session-Id", "irrelevant-session");
            r.Headers.Add("MCP-Protocol-Version", "irrelevant-version");
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(host.Key.Secret.Reveal(), text);
        Assert.DoesNotContain(host.Operator.Secret.Reveal(), text);
        var status = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.True(status.GetProperty("liveness").GetBoolean());
        Assert.True(status.GetProperty("readiness").GetBoolean());
        var info = status.GetProperty("host");
        Assert.Equal("ready", info.GetProperty("state").GetString());
        Assert.Equal(Environment.ProcessId, info.GetProperty("pid").GetInt32());
        Assert.Equal($"http://127.0.0.1:{host.Port}/mcp", info.GetProperty("endpoint").GetString());
        Assert.Equal(host.Settings.Capture().Revision, info.GetProperty("config_revision").GetInt64());
        Assert.True(info.GetProperty("uptime_seconds").GetDouble() >= 0);
        Assert.NotEmpty(info.GetProperty("version").GetString()!);
        Assert.True(DateTimeOffset.UtcNow - info.GetProperty("last_check_at").GetDateTimeOffset() < TimeSpan.FromSeconds(1));
        Assert.True(status.GetProperty("port").GetProperty("listening").GetBoolean());
        Assert.Equal(host.Port, status.GetProperty("port").GetProperty("configured").GetInt32());
        foreach (var id in new[] { "telegram_user", "telegram_bot", "bridge", "demo" })
        {
            var module = status.GetProperty("modules").GetProperty(id);
            Assert.Contains(module.GetProperty("lifecycle").GetString(), new[] { "disabled", "not_installed" });
            Assert.False(module.GetProperty("enabled").GetBoolean());
            Assert.Equal("not_connected", module.GetProperty("connection").GetString());
        }
    }

    [Theory]
    [InlineData("/status", "missing")]
    [InlineData("/status", "wrong")]
    [InlineData("/admin/stop", "missing")]
    [InlineData("/admin/stop", "wrong")]
    [InlineData("/admin/stop", "application")]
    [InlineData("/ADMIN/STOP/", "application")]
    [InlineData("/unknown", "missing")]
    public async Task Auth_matrix_rejects_unauthorized_without_stopping_host(string path, string credential)
    {
        await using var host = await Fixture.Start();
        var key = credential == "application" ? host.Key : credential == "wrong" ? host.Key with { Secret = SecretValue.FromValue("SYNTH_WRONG_KEY") } : null;
        using var response = await host.Send(path.Contains("stop", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get, path, key);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var alive = await host.Send(HttpMethod.Get, "/status", host.Key);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
    }

    [Theory]
    [InlineData("host", "/status")]
    [InlineData("origin", "/status")]
    [InlineData("host", "/admin/stop")]
    [InlineData("origin", "/admin/stop")]
    public async Task Management_keeps_host_and_origin_guards(string guard, string path)
    {
        await using var host = await Fixture.Start();
        using var response = await host.Send(path == "/status" ? HttpMethod.Get : HttpMethod.Post, path, host.Operator, modify: r =>
        {
            if (guard == "host") r.Headers.Host = "attacker.test";
            else r.Headers.Add("Origin", "https://attacker.test");
        });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_admin_method_and_oversized_body_do_not_stop_host()
    {
        await using var host = await Fixture.Start();
        using var wrongMethod = await host.Send(HttpMethod.Get, "/admin/stop", host.Operator);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
        using var large = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator, new string('x', 1048577));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        using var alive = await host.Send(HttpMethod.Get, "/status", host.Key);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        Assert.True(host.Settings.Revoke(host.Operator.KeyId).Success);
        using var revoked = await host.Send(HttpMethod.Get, "/status", host.Operator);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Status_tracks_revision_and_demo_but_admin_routes_are_never_tools()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        var tools = (await host.Rpc(List)).GetProperty("result").GetProperty("tools");
        Assert.Equal(DemoReadModule.ToolName, Assert.Single(tools.EnumerateArray()).GetProperty("name").GetString());
        foreach (var name in new[] { "status", "admin/stop" })
        {
            var result = await host.Rpc(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name, arguments = new { } } }));
            Assert.True(result.TryGetProperty("error", out _) || result.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        Assert.True(host.Settings.SaveAndApply(host.Settings.Desired with { Configuration = host.Settings.Desired.Configuration with { Modules = new() } }).Success);
        using var response = await host.Send(HttpMethod.Get, "/status", host.Operator);
        var status = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.Equal(host.Settings.Capture().Revision, status.GetProperty("host").GetProperty("config_revision").GetInt64());
        Assert.Equal("disabled", status.GetProperty("modules").GetProperty("demo").GetProperty("lifecycle").GetString());
    }

    [Fact]
    public async Task Operator_stop_acknowledges_promptly_drains_admitted_work_and_releases_port()
    {
        var module = new ControlledModule();
        await using var host = await Fixture.Start(module: module);
        await host.Init();
        var call = host.Rpc("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"demo.wait","arguments":{}}}""");
        await module.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var timer = Stopwatch.StartNew();
        using var stopping = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator, "ignored malformed body");
        Assert.Equal(HttpStatusCode.Accepted, stopping.StatusCode);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1));
        using var statusResponse = await host.Send(HttpMethod.Get, "/status", host.Key);
        var status = JsonSerializer.Deserialize<JsonElement>(await statusResponse.Content.ReadAsStringAsync());
        Assert.True(status.GetProperty("liveness").GetBoolean());
        Assert.False(status.GetProperty("readiness").GetBoolean());
        Assert.Equal("stopping", status.GetProperty("host").GetProperty("state").GetString());
        using var repeated = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        using var blocked = await host.Send(HttpMethod.Post, "/mcp", host.Key, List);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.False(module.Cancelled.Task.IsCompleted);
        module.Release.TrySetResult();
        Assert.False((await call).GetProperty("result").GetProperty("isError").GetBoolean());
        await host.Shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertSocketClosed(host.Port);
        Assert.True(module.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_budget_cancels_unfinished_work_and_closes_listener(bool ignoresCancellation)
    {
        var module = new ControlledModule { IgnoresCancellation = ignoresCancellation };
        await using var host = await Fixture.Start(module: module);
        await host.Init();
        var call = host.Rpc("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"demo.wait","arguments":{}}}""");
        await module.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var timer = Stopwatch.StartNew();
        using var stopping = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator);
        Assert.Equal(HttpStatusCode.Accepted, stopping.StatusCode);
        await module.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(18));
        await host.Shutdown.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.InRange(timer.Elapsed.TotalSeconds, 14, 18);
        await AssertSocketClosed(host.Port);
        module.Release.TrySetResult();
        try { await call; } catch (HttpRequestException) { } // Shutdown may abort an unfinished SSE response.
    }

    [Fact]
    public void Configuration_mutex_normalizes_paths_is_exclusive_and_releases()
    {
        var path = Path.Combine(Path.GetTempPath(), "McpHost-P1F-Lock-" + Guid.NewGuid().ToString("N"));
        using (var first = ConfigurationInstance.TryAcquire(path))
        {
            Assert.NotNull(first);
            using var second = ConfigurationInstance.TryAcquire(Path.Combine(path, ".") + Path.DirectorySeparatorChar);
            Assert.Null(second);
            using var other = ConfigurationInstance.TryAcquire(path + "-other");
            Assert.NotNull(other);
        }
        using var restarted = ConfigurationInstance.TryAcquire(path);
        Assert.NotNull(restarted);
    }

    [Fact]
    public async Task Second_process_fails_single_instance_and_first_stops_cleanly_then_restarts()
    {
        await using var host = await Fixture.Start(listen: false);
        using var first = StartProcess(host.DirectoryPath);
        var firstError = first.StandardError.ReadToEndAsync();
        await WaitReady(host);
        using (var second = StartProcess(host.DirectoryPath))
        {
            var error = second.StandardError.ReadToEndAsync();
            await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(1, second.ExitCode);
            Assert.Contains("Another host instance", await error);
        }
        Assert.False(first.HasExited);
        using (var stop = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator)) Assert.Equal(HttpStatusCode.Accepted, stop.StatusCode);
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(18));
        Assert.Equal(0, first.ExitCode);
        Assert.Empty(await firstError);
        using var restarted = StartProcess(host.DirectoryPath);
        var restartedError = restarted.StandardError.ReadToEndAsync();
        await WaitReady(host);
        using (var stop = await host.Send(HttpMethod.Post, "/admin/stop", host.Operator)) Assert.Equal(HttpStatusCode.Accepted, stop.StatusCode);
        await restarted.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(18));
        Assert.Equal(0, restarted.ExitCode);
        Assert.Empty(await restartedError);
    }

    [Fact]
    public async Task Occupied_port_process_fails_without_killing_listener_or_retaining_mutex()
    {
        await using var host = await Fixture.Start(listen: false);
        var listener = new TcpListener(IPAddress.Loopback, host.Port);
        listener.Start();
        try
        {
            using var child = StartProcess(host.DirectoryPath);
            var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(1, child.ExitCode);
            Assert.Contains("loopback port is occupied", await error);
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, host.Port);
            using var ownership = ConfigurationInstance.TryAcquire(host.DirectoryPath);
            Assert.NotNull(ownership);
        }
        finally { listener.Stop(); }
    }

    private static OwnedProcess StartProcess(string directory)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "McpHost.dll"));
        start.ArgumentList.Add("--config-path");
        start.ArgumentList.Add(directory);
        return new OwnedProcess(Process.Start(start)!);
    }
    private sealed class OwnedProcess(Process process) : IDisposable
    {
        public StreamReader StandardError => process.StandardError;
        public bool HasExited => process.HasExited;
        public int ExitCode => process.ExitCode;
        public Task WaitForExitAsync() => process.WaitForExitAsync();
        public void Dispose()
        {
            // Cleanup is restricted to this test's own child if an assertion fails.
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); }
            process.Dispose();
        }
    }

    private static async Task WaitReady(Fixture host)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                using var response = await host.Send(HttpMethod.Get, "/status", host.Operator);
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(30, deadline.Token);
        }
    }
    private static async Task AssertSocketClosed(int port)
    {
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsAnyAsync<SocketException>(() => socket.ConnectAsync(IPAddress.Loopback, port));
    }

    private sealed class ControlledModule : IHostModule
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public bool IgnoresCancellation { get; init; }
        public ModuleDescriptor Descriptor => new("demo", 1, "Synthetic controlled module", []);
        public ImmutableArray<ToolDescriptor> Tools => [new("demo.wait", "{\"type\":\"object\"}", "{\"type\":\"object\"}", ToolAccess.Read)];
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public ModuleStatus GetStatus() => new(ModuleState.Ready);
        public bool ValidateArguments(string name, JsonElement arguments) => true;
        public async Task<ModuleResult> ExecuteAsync(string name, JsonElement arguments, ModuleExecutionContext context)
        {
            Entered.TrySetResult();
            using var registration = IgnoresCancellation ? context.CancellationToken.Register(() => Cancelled.TrySetResult()) : default;
            try { if (IgnoresCancellation) await Release.Task; else await Release.Task.WaitAsync(context.CancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new { ok = true }));
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SettingsService Settings { get; init; }
        public required ApiKey Key { get; init; }
        public required ApiKey Operator { get; init; }
        public required int Port { get; init; }
        public required HttpClient Http { get; init; }
        public WebApplication? App { get; init; }
        public Task Shutdown { get; set; } = Task.CompletedTask;
        private string? _session;
        public static async Task<Fixture> Start(bool demo = true, IHostModule? module = null, bool listen = true)
        {
            var path = Path.Combine(Path.GetTempPath(), "McpHost-P1F-" + Guid.NewGuid().ToString("N"));
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var key = SettingsService.GenerateKey(KeyRole.Client, "synthetic-client", [new("demo", Operation.Read)]);
            var op = SettingsService.GenerateKey(KeyRole.Operator);
            var store = new SettingsStore(path);
            Assert.True(store.Save(new AppSettings { Keys = [key, op], Configuration = new() { Host = new() { Port = port }, Modules = new() { Demo = demo } } }).Success);
            var settings = new SettingsService(store);
            Assert.True(settings.Reload().Success);
            var app = listen ? McpGateway.Build(settings, new ModuleRegistry(settings, [new(module ?? new DemoReadModule(), f => f.Demo)])) : null;
            var fixture = new Fixture
            {
                DirectoryPath = path, Settings = settings, Key = key, Operator = op, Port = port, App = app,
                Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(25) }
            };
            if (app is not null) { await app.StartAsync(); fixture.Shutdown = app.WaitForShutdownAsync(); }
            return fixture;
        }
        public Task<HttpResponseMessage> Send(HttpMethod method, string path, ApiKey? key, string? body = null, Action<HttpRequestMessage>? modify = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret.Reveal());
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (path == "/mcp")
            {
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                if (_session is not null) request.Headers.Add("Mcp-Session-Id", _session);
                request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            }
            modify?.Invoke(request);
            return Http.SendAsync(request);
        }
        public async Task Init()
        {
            using var response = await Send(HttpMethod.Post, "/mcp", Key, Initialize);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            _session = response.Headers.GetValues("Mcp-Session-Id").Single();
            using var notification = await Send(HttpMethod.Post, "/mcp", Key, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            Assert.Equal(HttpStatusCode.Accepted, notification.StatusCode);
        }
        public async Task<JsonElement> Rpc(string body)
        {
            using var response = await Send(HttpMethod.Post, "/mcp", Key, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                text = text.Split('\n').First(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            if (App is not null)
            {
                App.Lifetime.StopApplication();
                await Shutdown.WaitAsync(TimeSpan.FromSeconds(18));
                await App.DisposeAsync();
            }
            var path = Path.GetFullPath(DirectoryPath);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path).StartsWith("McpHost-P1F-", StringComparison.Ordinal))
                Directory.Delete(path, recursive: true);
        }
    }
}
