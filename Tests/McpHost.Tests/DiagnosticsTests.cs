using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Diagnostics;
using McpHost.Core.HostControl;
using McpHost.Core.Modules;
using McpHost.Core.Runner;
using McpHost.Core.Settings;
using McpHost.StdioShim;
using Microsoft.Extensions.Logging;
using Xunit;

namespace McpHost.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private const string Marker = "SYNTHETIC_SECRET_MARKER_P1J_0123456789_ABCDEFGHIJK";
    private readonly string _path = Path.Combine(Path.GetTempPath(), "McpHost-P1J-" + Guid.NewGuid().ToString("N"));
    private SettingsService Settings(int port = 17841)
    {
        var store = new SettingsStore(_path);
        var key = SettingsService.GenerateKey(KeyRole.SharedApplication, scopes: [new("demo", Operation.Read)]) with { Secret = SecretValue.FromValue(Marker) };
        Assert.True(store.Save(new AppSettings { Keys = [key], Configuration = new() { Host = new() { Port = port }, Modules = new() { Demo = true }, Runtime = new() { Parallelism = 1, QueueCapacity = 1 } } }).Success);
        var service = new SettingsService(store); Assert.True(service.Reload().Success); return service;
    }
    private static void Clean(string text) => Assert.False(text.Contains(Marker, StringComparison.Ordinal), "Synthetic marker escaped the diagnostic boundary.");
    private static JsonElement[] Records(ProtectedJsonl files) => files.Files().SelectMany(f => File.ReadLines(f.FullName)).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
    private static void Scan(IEnumerable<string> files) { foreach (var file in files) Clean(File.ReadAllText(file)); }

    [Fact]
    public void Shared_sanitizer_handles_known_values_credentials_json_tokens_and_safe_codes()
    {
        var sanitizer = new SecretSanitizer(); sanitizer.Register([SecretValue.FromValue(Marker)]);
        Clean(sanitizer.Text("Bearer " + Marker));
        Clean(sanitizer.Text("Authorization: Bearer " + Marker));
        foreach (var field in new[] { "api_id", "api_hash", "otp", "password", "session_data", "bot_token" })
        {
            Assert.DoesNotContain("private-value", sanitizer.Text(field + "=private-value"));
            var json = sanitizer.Json(JsonSerializer.SerializeToElement(new Dictionary<string, object> { [field] = 123456 }));
            Assert.Equal("[REDACTED]", json.GetProperty(field).GetString());
        }
        Assert.Equal("[REDACTED]", sanitizer.Text("kP9rD2xZ7mL4vQ8aN5tW0eF6gH3jB1sC"));
        Assert.Equal("MODULE_UNAVAILABLE", sanitizer.Text("MODULE_UNAVAILABLE"));
        var correlation = Guid.NewGuid().ToString("N"); Assert.Equal(correlation, sanitizer.Text(correlation));
        Clean(sanitizer.Json(JsonSerializer.SerializeToElement(new { text = Marker, Authorization = "Bearer " + Marker })).GetRawText());
        Clean(SecretSanitizer.ExceptionSummary(new InvalidOperationException(Marker, new Exception(Marker))));
        Assert.Equal("JsonException: invalid document.", SecretSanitizer.ExceptionSummary(new JsonException(Marker)));
    }
    [Fact]
    public void Defaults_rotation_retention_export_and_repository_guard_are_enforced()
    {
        var sanitizer = new SecretSanitizer(); sanitizer.Register([SecretValue.FromValue(Marker)]);
        var defaults = new LogStorageOptions(); Assert.Equal(10 * 1024 * 1024, defaults.MaximumBytes); Assert.Equal(10, defaults.MaximumFiles); Assert.Equal(14, defaults.RetentionDays);
        var directory = Path.Combine(_path, "rolling");
        var files = new ProtectedJsonl(directory, sanitizer, new(MaximumBytes: 256, MaximumFiles: 3));
        for (int i = 0; i < 12; i++) Assert.True(files.Append(new { utc_time = DateTimeOffset.UtcNow, code = "SettingsFailure", exception = Marker, settings_error = "InvalidConfiguration" }));
        Assert.InRange(files.Files().Length, 1, 3); Assert.All(files.Files(), f => Assert.True(f.Length <= 256)); Scan(files.Files().Select(f => f.FullName));
        var old = files.Files()[0].FullName; File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-15));
        Assert.True(files.Append(new { code = "HostStarted" })); Assert.False(File.Exists(old));
        if (OperatingSystem.IsWindows())
        {
            var agedActive = files.Files()[0].FullName;
            File.SetCreationTimeUtc(agedActive, DateTime.UtcNow.AddDays(-15));
            File.SetLastWriteTimeUtc(agedActive, DateTime.UtcNow);
            Assert.True(files.Append(new { code = "HostStarted" })); Assert.False(File.Exists(agedActive));
        }
        // Reintroduce a synthetic marker into a legacy record to prove export performs a fresh scrub.
        var exportSource = new ProtectedJsonl(Path.Combine(_path, "legacy"), sanitizer);
        Assert.True(exportSource.Append(new { code = "HostStarted" }));
        File.AppendAllText(exportSource.Files()[0].FullName, JsonSerializer.Serialize(new { code = "SettingsFailure", exception = Marker, payload = Marker }) + "\n");
        var export = Path.Combine(_path, "export"); Assert.True(DiagnosticExport.Write([exportSource], export, sanitizer));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(export, "diagnostics-export.jsonl")).Length);
        Scan(Directory.GetFiles(export)); Assert.DoesNotContain("payload", File.ReadAllText(Path.Combine(export, "diagnostics-export.jsonl")));
        var repo = Path.Combine(_path, "fake-repo"); Directory.CreateDirectory(repo); File.WriteAllText(Path.Combine(repo, "McpHost.slnx"), "");
        Assert.Null(new ProtectedJsonl(Path.Combine(repo, "logs"), sanitizer).DirectoryPath);
        Assert.False(DiagnosticExport.Write([files], repo, sanitizer));
    }
    [Fact]
    public async Task Concurrent_append_keeps_complete_records_with_no_payload_fields()
    {
        var hub = Settings().Diagnostics;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => hub.Record(new(DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"), null, "shared-application", "demo", "demo.test", AuditOutcome.Success, 1, null)))));
        var records = Records(hub.AuditFiles); Assert.Equal(20, records.Length);
        Assert.All(records, record => Assert.Equal(9, record.EnumerateObject().Count()));
        Scan(hub.AuditFiles.Files().Select(f => f.FullName));
    }
    [Fact]
    public void Authentication_limiter_bounds_emissions_and_resets_without_key_labels()
    {
        var clock = new Clock(); var limiter = new AuthFailureLimiter(3, TimeSpan.FromMinutes(1), clock);
        Assert.Equal(3, Enumerable.Range(0, 50).Count(_ => limiter.TryAcquire())); clock.Advance(TimeSpan.FromMinutes(1)); Assert.True(limiter.TryAcquire());
        var hub = Settings().Diagnostics;
        for (int i = 0; i < 100; i++) hub.AuthenticationFailed();
        Assert.Equal(5, Records(hub.DiagnosticFiles).Count(r => r.GetProperty("code").GetString() == "AuthFailure"));
        Scan(hub.DiagnosticFiles.Files().Select(f => f.FullName));
    }
    [Fact]
    public void Settings_errors_and_framework_sdk_formatter_cannot_leak_exceptions_or_state()
    {
        var settings = Settings(); var hub = settings.Diagnostics;
        using var provider = new SafeLoggerProvider(hub); var logger = provider.CreateLogger(Marker);
        logger.Log(LogLevel.Error, new EventId(1, Marker), Marker, new HttpRequestException(Marker), (_, _) => throw new Exception("Formatter must not be called."));
        var corrupt = Path.Combine(_path, "settings.json"); File.WriteAllText(corrupt, "{" + Marker);
        Assert.False(settings.Reload().Success);
        var protection = new SettingsStore(_path, new FailingProtector());
        Assert.False(protection.Save(new AppSettings { Protection = SecretProtection.DpapiCurrentUser, Keys = [SettingsService.GenerateKey(KeyRole.SharedApplication)] }).Success);
        var records = Records(hub.DiagnosticFiles);
        Assert.Contains(records, r => r.GetProperty("code").GetString() == "SdkFailure");
        Assert.Contains(records, r => r.GetProperty("code").GetString() == "SettingsFailure");
        Scan(hub.DiagnosticFiles.Files().Select(f => f.FullName));
    }
    [Fact]
    public async Task Registry_audits_success_exception_cancel_timeout_queue_limit_and_parse_errors()
    {
        var settings = Settings(); var module = new Module();
        await using var registry = new ModuleRegistry(settings, [new(module, f => f.Demo)]); await registry.InitializeAsync();
        var result = await registry.ExecuteAsync("demo.test", JsonSerializer.Serialize(new { secret = Marker, read_content = "private-user-content" }), registry.Authenticate(Marker)); Assert.False(result.IsError);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Equal(ToolErrorCode.CANCELLED, (await registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker, cancellationToken: cancelled.Token))).Error!.Code);
        Assert.Equal(ToolErrorCode.TIMEOUT, (await registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker, DateTimeOffset.UtcNow.AddSeconds(-1)))).Error!.Code);
        Assert.NotNull((await registry.ExecuteAsync(Marker, "{" + Marker, registry.Authenticate(Marker))).ProtocolError);
        module.Wait = true;
        var first = registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker)); await module.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker));
        Assert.Equal(ToolErrorCode.RATE_LIMITED, (await registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker))).Error!.Code);
        Assert.Equal(1, registry.GetStatus().Single().PendingCalls);
        module.Release.TrySetResult(); await Task.WhenAll(first, second);
        module.Wait = false; module.Fail = true;
        Assert.Equal(ToolErrorCode.MODULE_UNAVAILABLE, (await registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker))).Error!.Code);
        var audit = Records(settings.Diagnostics.AuditFiles); Assert.Equal(8, audit.Length);
        Assert.All(audit, r =>
        {
            Assert.True(DateTimeOffset.TryParse(r.GetProperty("utc_time").GetString(), out var time)); Assert.Equal(TimeSpan.Zero, time.Offset);
            Assert.True(Guid.TryParse(r.GetProperty("correlation_id").GetString(), out _)); Assert.Equal(JsonValueKind.Null, r.GetProperty("operation_id").ValueKind);
            Assert.Equal("shared-application", r.GetProperty("client_id").GetString()); Assert.True(r.GetProperty("duration_ms").GetDouble() >= 0);
            Assert.False(r.GetRawText().Contains("private-user-content", StringComparison.Ordinal)); Clean(r.GetRawText());
        });
        Assert.Contains(audit, r => r.GetProperty("outcome").GetString() == "Cancelled"); Assert.Contains(audit, r => r.GetProperty("outcome").GetString() == "Timeout");
        Assert.Contains(audit, r => r.GetProperty("safe_code").GetString() == "RATE_LIMITED");
        Scan(settings.Diagnostics.DiagnosticFiles.Files().Select(f => f.FullName));
    }
    [Fact]
    public async Task Unavailable_audit_degrades_read_without_throwing()
    {
        var settings = Settings(); File.WriteAllText(Path.Combine(_path, "audit"), "blocked");
        await using var registry = new ModuleRegistry(settings, [new(new Module(), _ => true)]); await registry.InitializeAsync();
        Assert.False((await registry.ExecuteAsync("demo.test", "{}", registry.Authenticate(Marker))).IsError);
        Assert.False(settings.Diagnostics.AuditAvailable);
        Assert.Contains(Records(settings.Diagnostics.DiagnosticFiles), r => r.GetProperty("code").GetString() == "AuditUnavailable");
    }
    [Fact]
    public async Task Real_gateway_runner_shim_status_and_exports_pass_marker_scan()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var settings = Settings(port); var module = new Module();
        await using var registry = new ModuleRegistry(settings, [new(module, _ => true)]);
        await using var app = McpGateway.Build(settings, registry); await app.StartAsync();
        try
        {
            using var runner = new McpRunnerClient(settings);
            Assert.Equal(RunnerOutcome.Ok, (await runner.ConnectAsync(settings.Current.Keys[0].KeyId)).Outcome);
            var result = await runner.CallAsync("demo.test", "{}"); Assert.Equal(RunnerOutcome.Ok, result.Outcome); Clean(result.Json);
            module.Fail = true; var failure = await runner.CallAsync("demo.test", "{}"); Assert.Equal(RunnerOutcome.Error, failure.Outcome); Clean(failure.Json);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            for (int i = 0; i < 12; i++)
            {
                using var denied = new HttpRequestMessage(HttpMethod.Get, "/status"); denied.Headers.Authorization = new("Bearer", "wrong-" + Marker);
                using var response = await http.SendAsync(denied); Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            using (var malformed = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
            {
                malformed.Headers.Authorization = new("Bearer", Marker); malformed.Content = new StringContent("{" + Marker, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(malformed); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/status"); statusRequest.Headers.Authorization = new("Bearer", Marker);
            using var statusResponse = await http.SendAsync(statusRequest); var statusBytes = await statusResponse.Content.ReadAsByteArrayAsync();
            Assert.NotNull(HostStatus.Parse(statusBytes)); var status = JsonSerializer.Deserialize<JsonElement>(statusBytes);
            Assert.Equal(2, status.GetProperty("metrics").GetProperty("calls").GetInt64());
            Assert.Equal(1, status.GetProperty("metrics").GetProperty("failures").GetProperty("MODULE_UNAVAILABLE").GetInt64()); Clean(status.GetRawText());
            var stderr = new StringWriter(); using var stdout = new MemoryStream();
            await ShimApplication.RunAsync(["--bad=" + Marker], Stream.Null, stdout, stderr); Clean(stderr.ToString()); Assert.Equal(0, stdout.Length);
            using (var bridge = new StdioBridge(settings))
                await bridge.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes("{" + Marker + "\n")), stdout, stderr);
            Clean(stderr.ToString()); Clean(Encoding.UTF8.GetString(stdout.ToArray()));
            var hub = settings.Diagnostics; hub.Stderr(stderr, "Authorization: Bearer " + Marker); Clean(stderr.ToString());
            using var failedRunner = new McpRunnerClient(settings, handler: new FailingHandler());
            var failedConnect = await failedRunner.ConnectAsync(settings.Current.Keys[0].KeyId); Clean(failedConnect.Message);
            Assert.Equal(5, Records(hub.DiagnosticFiles).Count(r => r.GetProperty("code").GetString() == "AuthFailure"));
            Assert.True(hub.Export(Path.Combine(_path, "export")));
            Scan(hub.DiagnosticFiles.Files().Concat(hub.AuditFiles.Files()).Select(f => f.FullName).Concat(Directory.GetFiles(Path.Combine(_path, "export"))));
            Assert.All(Records(hub.AuditFiles), r => Assert.False(r.GetRawText().Contains("read_content", StringComparison.Ordinal)));
        }
        finally { await app.StopAsync(); }
    }
    [Fact]
    public void Shipped_docs_templates_and_fixtures_do_not_contain_marker()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "McpHost.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var directories = new List<string> { Path.Combine(root.FullName, "docs") };
        foreach (var name in new[] { "templates", "fixtures" })
            directories.AddRange(Directory.EnumerateDirectories(root.FullName, name, SearchOption.AllDirectories)
                .Where(p => !p.Split(Path.DirectorySeparatorChar).Any(part => part is "Tests" or ".build" or "bin" or "obj" or ".git")));
        var files = directories.Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories)).ToArray();
        Assert.NotEmpty(files); Scan(files);
    }
    [WindowsAclFact]
    public void Windows_log_acl_grants_only_current_user_and_restricts_inheritance()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Settings().Diagnostics.DiagnosticFiles; Assert.True(files.Append(new { code = "HostStarted" }));
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectoryInfo(files.DirectoryPath!).GetAccessControl(); Assert.True(acl.AreAccessRulesProtected);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) Assert.Equal(identity.User, rule.IdentityReference);
        var fileAcl = files.Files()[0].GetAccessControl();
        foreach (FileSystemAccessRule rule in fileAcl.GetAccessRules(true, true, typeof(SecurityIdentifier))) Assert.Equal(identity.User, rule.IdentityReference);
    }
    private sealed class FailingProtector : ISecretProtector
    { public byte[] Protect(byte[] plaintext) => throw new System.Security.Cryptography.CryptographicException(Marker); public byte[] Unprotect(byte[] ciphertext) => throw new System.Security.Cryptography.CryptographicException(Marker); }
    private sealed class FailingHandler : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => throw new HttpRequestException(Marker); }
    private sealed class Module : IHostModule
    {
        public bool Fail, Wait;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModuleDescriptor Descriptor => new("demo", 1, "Synthetic module", []);
        public ImmutableArray<ToolDescriptor> Tools => [new("demo.test", "{\"type\":\"object\"}", "{\"type\":\"object\"}", ToolAccess.Read)];
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public ModuleStatus GetStatus() => new(ModuleState.Ready);
        public bool ValidateArguments(string name, JsonElement arguments) => true;
        public async Task<ModuleResult> ExecuteAsync(string name, JsonElement arguments, ModuleExecutionContext context)
        {
            if (Fail) throw new InvalidOperationException(Marker);
            if (Wait) { Entered.TrySetResult(); await Release.Task.WaitAsync(context.CancellationToken); }
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new { text = Marker }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }
    public void Dispose()
    {
        var target = Path.GetFullPath(_path); var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1J-", StringComparison.Ordinal) && Directory.Exists(target)) Directory.Delete(target, true);
    }
}
