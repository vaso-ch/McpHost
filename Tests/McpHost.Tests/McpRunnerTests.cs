using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Runner;
using McpHost.Core.Settings;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace McpHost.Tests;

public sealed class McpRunnerTests : IDisposable
{
    private const string Marker = "SYNTH_P1I_KEY_012345678901234567890123456789";
    private const string CorrelationId = "synthetic-correlation-1";
    private readonly string _path = Path.Combine(Path.GetTempPath(), "McpHost-P1I-" + Guid.NewGuid().ToString("N"));
    private SettingsService Setup(bool application = true, int port = 17841, bool demo = true)
    {
        var store = new SettingsStore(_path);
        var key = SettingsService.GenerateKey(KeyRole.Client, "synthetic-runner", [new("demo", Operation.Read)]) with { Secret = SecretValue.FromValue(Marker) };
        Assert.True(store.Save(new AppSettings
        {
            Keys = application ? [key, SettingsService.GenerateKey(KeyRole.Operator)] : [SettingsService.GenerateKey(KeyRole.Operator)],
            Configuration = new() { Host = new() { Port = port }, Modules = new() { Demo = demo } }
        }).Success);
        return Load();
    }
    private SettingsService Load() { var settings = new SettingsService(new SettingsStore(_path)); Assert.True(settings.Reload().Success); return settings; }
    private static string KeyId(SettingsService settings) => settings.Current.Keys.Single(k => k.Role == KeyRole.Client).KeyId;
    private static string JsonBody(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
    private static string Method(HttpRequestMessage request) => JsonSerializer.Deserialize<JsonElement>(JsonBody(request)).GetProperty("method").GetString()!;
    private static HttpResponseMessage Reply(HttpRequestMessage request, object result, bool sse = false)
    {
        var id = JsonSerializer.Deserialize<JsonElement>(JsonBody(request)).GetProperty("id").GetInt64();
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
        return new(HttpStatusCode.OK) { Content = new StringContent(sse ? ": keepalive\r\nevent: message\r\ndata: " + json + "\r\n\r\n" : json, Encoding.UTF8, sse ? "text/event-stream" : "application/json") };
    }
    private static HttpResponseMessage Normal(HttpRequestMessage request, bool sse = false)
    {
        if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.OK);
        var method = Method(request);
        if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
        if (method == "initialize")
        {
            var response = Reply(request, new { protocolVersion = McpRunnerClient.ProtocolVersion, capabilities = new { tools = new { } }, serverInfo = new { name = "synthetic", version = "1" } }, sse);
            response.Headers.Add("Mcp-Session-Id", "synthetic-session"); return response;
        }
        if (method == "tools/list") return Reply(request, new { tools = new[] { new { name = "demo.list_items", description = "Synthetic demo", inputSchema = new { type = "object" } } } }, sse);
        return Reply(request, new { isError = false, structuredContent = new { items = new[] { new { id = "demo-0001" }, new { id = "demo-0002" } } }, _meta = new { correlation_id = CorrelationId } }, sse);
    }
    private static void NoSecret(RunnerResult result) => Assert.False((result.Message + result.Json + result.CorrelationId + result + JsonSerializer.Serialize(result.Tools)).Contains(Marker, StringComparison.Ordinal));

    [Fact]
    public void Html_response_decodes_unicode_escapes_builds_tables_and_escapes_markup()
    {
        const string json = """{"jsonrpc":"2.0","result":{"structuredContent":{"items":[{"name":"\u041f\u0440\u0438\u0432\u0435\u0442","detail":{"text":"<script>alert(1)</script>"}},{"name":"Мир","detail":null}]}},"id":1}""";
        var html = RunnerResponseHtml.Render(json);
        Assert.Contains("Привет", html);
        Assert.Contains("<table>", html);
        Assert.Contains("+ show Object", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("Raw JSON", RunnerResponseHtml.Render("not json"));
    }

    [Fact]
    public void Form_schema_builds_validated_arguments_and_loads_raw_json()
    {
        const string schema = """
            {"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat"],"description":"Recipient kind"},"peer_id":{"type":"integer","minimum":1,"maximum":100},"text":{"type":"string","minLength":1,"maxLength":12},"mark_read":{"type":"boolean"},"folder":{"type":["string","null"],"enum":["main","archived",null]},"cursor":{"type":["string","null"]}},"required":["peer_type","peer_id","text"],"additionalProperties":false}
            """;
        Assert.True(RunnerArgumentForm.TryCreate(schema, out var form, out var error), error);
        Assert.NotNull(form);
        Assert.Equal(6, form.Fields.Length);
        Assert.Equal("Recipient kind", form.Fields[0].Description);
        Assert.Contains("Required", form.Fields[1].Hint);
        Assert.Contains("max 100", form.Fields[1].Hint);
        Assert.False(form.TrySerialize(new Dictionary<string, string?>(), out _, out _));
        var values = new Dictionary<string, string?>
        {
            ["peer_type"] = "\"user\"", ["peer_id"] = "11", ["text"] = "hello",
            ["mark_read"] = "false", ["folder"] = "null", ["cursor"] = RunnerArgumentForm.ExplicitNull
        };
        Assert.True(form.TrySerialize(values, out var json, out error), error);
        var parsed = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal("user", parsed.GetProperty("peer_type").GetString());
        Assert.Equal(11, parsed.GetProperty("peer_id").GetInt32());
        Assert.Equal(JsonValueKind.Null, parsed.GetProperty("folder").ValueKind);
        Assert.Equal(JsonValueKind.Null, parsed.GetProperty("cursor").ValueKind);
        Assert.True(form.TryLoad(json, out var loaded, out error), error);
        Assert.Equal(values["peer_type"], loaded["peer_type"]);
        Assert.Equal(RunnerArgumentForm.ExplicitNull, loaded["cursor"]);
        values["peer_id"] = "101";
        Assert.False(form.TrySerialize(values, out _, out _));
        values["peer_id"] = "11"; values["peer_type"] = "\"channel\"";
        Assert.False(form.TrySerialize(values, out _, out _));
        Assert.False(form.TryLoad("{\"unexpected\":1}", out _, out _));
        Assert.True(form.TryLoad("{}", out _, out error), error);
        Assert.False(RunnerArgumentForm.TryCreate("""{"type":"object","properties":{"code":{"type":"string","pattern":"^[A-Z]+$"}},"additionalProperties":false}""", out _, out _));
        Assert.False(RunnerArgumentForm.TryCreate("""{"type":"object","properties":{},"required":["missing"],"additionalProperties":false}""", out _, out _));
    }

    [Fact]
    public void Demo_capable_profile_is_first_even_when_an_unscoped_shared_key_was_created_earlier()
    {
        var settings = Setup();
        var shared = SettingsService.GenerateKey(KeyRole.SharedApplication);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = settings.Desired.Keys.Insert(0, shared) }).Success);
        using var runner = new McpRunnerClient(settings);
        Assert.Equal(KeyId(settings), runner.Profiles[0].KeyId);
    }

    [Fact]
    public void Enabled_telegram_user_read_profile_is_selected_before_demo()
    {
        var settings = Setup();
        var editor = new SettingsEditor(settings);
        editor.Configuration = editor.Configuration with { Modules = editor.Configuration.Modules with { TelegramUser = true } };
        Assert.True(editor.EnsureTelegramUserRunnerProfile(out var created));
        Assert.True(created);
        Assert.True(editor.Save().Success);
        using var runner = new McpRunnerClient(settings);
        Assert.StartsWith("local-telegram-user", runner.Profiles[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_catalog_explains_missing_telegram_user_scope()
    {
        var settings = Setup();
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Modules = settings.Desired.Configuration.Modules with { TelegramUser = true } }
        }).Success);
        using var runner = new McpRunnerClient(settings, handler: new Handler((request, _) =>
            Task.FromResult(Method(request) == "tools/list" ? Reply(request, new { tools = Array.Empty<object>() }) : Normal(request))));
        var result = await runner.ConnectAsync(KeyId(settings));
        Assert.Equal(RunnerOutcome.Ok, result.Outcome);
        Assert.Empty(result.Tools);
        Assert.Contains("telegram_user:read", result.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connect_list_call_use_headers_only_session_protocol_and_pretty_body(bool sse)
    {
        var settings = Setup(); var methods = new List<string>(); var requests = new List<HttpRequestMessage>();
        using var client = new McpRunnerClient(settings, handler: new Handler((request, _) =>
        {
            requests.Add(request);
            Assert.Equal("http://127.0.0.1:17841/mcp", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(settings.Current.Keys.Single(k => k.Role == KeyRole.Client).Secret.Matches(request.Headers.Authorization?.Parameter));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(McpRunnerClient.ProtocolVersion, request.Headers.GetValues("MCP-Protocol-Version").Single());
            Assert.Contains(request.Headers.Accept, a => a.MediaType == "application/json");
            Assert.Contains(request.Headers.Accept, a => a.MediaType == "text/event-stream");
            Assert.False(JsonBody(request).Contains(Marker, StringComparison.Ordinal));
            var method = Method(request); methods.Add(method);
            Assert.Equal(method != "initialize", request.Headers.Contains("Mcp-Session-Id"));
            return Task.FromResult(Normal(request, sse));
        }));
        Assert.Single(client.Profiles); Assert.False(client.Profiles[0].Label.Contains(Marker, StringComparison.Ordinal));
        var connected = await client.ConnectAsync(KeyId(settings)); Assert.Equal(RunnerOutcome.Ok, connected.Outcome);
        Assert.Equal("demo.list_items", Assert.Single(connected.Tools).Name);
        var called = await client.CallAsync("demo.list_items", "{\"limit\":2}");
        Assert.Equal(RunnerOutcome.Ok, called.Outcome); Assert.Equal(CorrelationId, called.CorrelationId);
        Assert.Contains("\n  ", called.Json); Assert.True(called.Elapsed >= TimeSpan.Zero); NoSecret(called);
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list", "tools/call" }, methods);
        Assert.All(requests, request => Assert.Null(request.Headers.Authorization));
    }
    [Theory]
    [InlineData("{")]
    [InlineData("{\"secret\": SYNTH_P1I_KEY_012345678901234567890123456789}")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task Invalid_arguments_are_rejected_locally_without_http(string arguments)
    {
        int sent = 0; using var client = new McpRunnerClient(Setup(), handler: new Handler((r, _) => { sent++; return Task.FromResult(Normal(r)); }));
        var result = await client.CallAsync("demo.list_items", arguments);
        Assert.Equal(RunnerOutcome.InvalidArguments, result.Outcome); Assert.Equal(0, sent); NoSecret(result);
    }
    [Fact]
    public async Task Key_material_in_arguments_is_rejected_and_echoed_response_material_is_redacted()
    {
        var settings = Setup(); int calls = 0;
        using var client = new McpRunnerClient(settings, handler: new Handler((r, _) =>
        {
            if (Method(r) != "tools/call") return Task.FromResult(Normal(r));
            calls++; return Task.FromResult(Reply(r, new { structuredContent = new { text = Marker, Authorization = "Bearer " + Marker }, _meta = new { correlation_id = CorrelationId } }));
        }));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome);
        var rejected = await client.CallAsync("demo.list_items", JsonSerializer.Serialize(new { text = Marker }));
        Assert.Equal(RunnerOutcome.InvalidArguments, rejected.Outcome); Assert.Equal(0, calls); NoSecret(rejected);
        var response = await client.CallAsync("demo.list_items", "{}"); Assert.Equal(1, calls); NoSecret(response);
        Assert.Contains("[REDACTED]", response.Json);
    }
    [Fact]
    public async Task Operator_only_profile_cannot_initialize_or_call_tools()
    {
        var settings = Setup(application: false); int sent = 0;
        using var client = new McpRunnerClient(settings, handler: new Handler((r, _) => { sent++; return Task.FromResult(Normal(r)); }));
        Assert.Empty(client.Profiles);
        Assert.Equal(RunnerOutcome.Error, (await client.ConnectAsync(settings.Current.Keys.Single().KeyId)).Outcome);
        Assert.Equal(RunnerOutcome.Error, (await client.ConnectAsync("missing" )).Outcome); Assert.Equal(0, sent);
    }
    [Fact]
    public async Task Cancel_interrupts_http_and_requires_explicit_reconnect()
    {
        var settings = Setup(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new McpRunnerClient(settings, handler: new Handler(async (r, token) =>
        {
            if (Method(r) != "tools/call") return Normal(r);
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            return Normal(r);
        }));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome);
        using var cancel = new CancellationTokenSource();
        var call = client.CallAsync("demo.list_items", "{}", cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
        var result = await call; await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunnerOutcome.Cancelled, result.Outcome); Assert.False(client.IsConnected); NoSecret(result);
        Assert.Equal(RunnerOutcome.Error, (await client.CallAsync("demo.list_items", "{}")).Outcome);
    }
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(413)]
    [InlineData(429)]
    [InlineData(302)]
    public async Task Http_failures_drop_session_and_return_fixed_messages(int status)
    {
        var settings = Setup(); bool reject = false;
        using var client = new McpRunnerClient(settings, handler: new Handler((r, _) => Task.FromResult(reject
            ? new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(Marker) } : Normal(r))));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome); reject = true;
        var result = await client.CallAsync("demo.list_items", "{}");
        Assert.Equal(RunnerOutcome.Error, result.Outcome); Assert.False(client.IsConnected); Assert.Empty(result.Json); NoSecret(result);
    }
    [Fact]
    public async Task Host_unavailable_is_safe_and_never_retried()
    {
        var settings = Setup(); int sent = 0;
        using var client = new McpRunnerClient(settings, handler: new Handler((_, _) => { sent++; throw new HttpRequestException(Marker); }));
        var result = await client.ConnectAsync(KeyId(settings)); Assert.Equal(RunnerOutcome.Error, result.Outcome); Assert.Equal(1, sent); NoSecret(result);
    }
    [Theory]
    [InlineData("revoke")]
    [InlineData("rotate")]
    [InlineData("policy")]
    [InlineData("port")]
    public async Task Settings_changes_invalidate_session_and_catalog(string change)
    {
        var settings = Setup(); int sent = 0; int port = 17841;
        using var client = new McpRunnerClient(settings, () => port, new Handler((r, _) => { sent++; return Task.FromResult(Normal(r)); }));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome);
        switch (change)
        {
            case "revoke": Assert.True(settings.Revoke(KeyId(settings)).Success); break;
            case "rotate": Assert.True(settings.Rotate(KeyId(settings), TimeSpan.Zero, out _).Success); break;
            case "policy": Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with { Modules = new() } }).Success); break;
            case "port": port++; client.RefreshSettings(); break;
        }
        Assert.False(client.IsConnected); Assert.Empty(client.Tools);
        var result = await client.CallAsync("demo.list_items", "{}"); Assert.Equal(RunnerOutcome.Error, result.Outcome); Assert.Equal(3, sent);
    }
    [Fact]
    public async Task Unchanged_reload_preserves_session_and_disconnect_deletes_it()
    {
        var settings = Setup(); bool deleted = false;
        using var client = new McpRunnerClient(settings, handler: new Handler((r, _) =>
        {
            if (r.Method == HttpMethod.Delete) { deleted = true; Assert.True(r.Headers.Contains("Mcp-Session-Id")); }
            return Task.FromResult(Normal(r));
        }));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome);
        Assert.True(client.RefreshSettings()); Assert.True(client.IsConnected);
        Assert.Equal(RunnerOutcome.Ok, (await client.ListToolsAsync()).Outcome);
        await client.DisconnectAsync(); Assert.True(deleted); Assert.False(client.IsConnected); Assert.Empty(client.Tools);
    }
    [Theory]
    [InlineData("id")]
    [InlineData("session")]
    [InlineData("size")]
    [InlineData("malformed")]
    public async Task Invalid_protocol_or_oversized_response_requires_reconnect(string failure)
    {
        var settings = Setup(); bool bad = false;
        using var client = new McpRunnerClient(settings, handler: new Handler((r, _) =>
        {
            var response = Normal(r); if (!bad) return Task.FromResult(response);
            if (failure == "session") response.Headers.Add("Mcp-Session-Id", "different-session");
            else response.Content = new StringContent(failure == "id" ? "{\"jsonrpc\":\"2.0\",\"id\":999,\"result\":{}}" : failure == "size" ? new string('x', 1048577) : "{", Encoding.UTF8, "application/json");
            return Task.FromResult(response);
        }));
        Assert.Equal(RunnerOutcome.Ok, (await client.ConnectAsync(KeyId(settings))).Outcome); bad = true;
        var result = await client.CallAsync("demo.list_items", "{}"); Assert.Equal(RunnerOutcome.Error, result.Outcome); Assert.False(client.IsConnected); NoSecret(result);
    }
    [Fact]
    public async Task Real_gateway_demo_list_call_policy_errors_and_revocation()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var hostSettings = Setup(port: port);
        await using var registry = new ModuleRegistry(hostSettings, [new(new DemoReadModule(), f => f.Demo)]);
        await using var app = McpGateway.Build(hostSettings, registry); await app.StartAsync();
        try
        {
            using var client = new McpRunnerClient(Load());
            var connected = await client.ConnectAsync(KeyId(hostSettings)); Assert.Equal(RunnerOutcome.Ok, connected.Outcome);
            Assert.Equal(DemoReadModule.ToolName, Assert.Single(connected.Tools).Name);
            var called = await client.CallAsync(DemoReadModule.ToolName, "{\"limit\":2}");
            Assert.Equal(RunnerOutcome.Ok, called.Outcome); NoSecret(called);
            var body = JsonSerializer.Deserialize<JsonElement>(called.Json);
            Assert.Equal(2, body.GetProperty("result").GetProperty("structuredContent").GetProperty("items").GetArrayLength());
            Assert.NotNull(called.CorrelationId); Assert.Contains("\n  ", called.Json);
            var invalid = await client.CallAsync(DemoReadModule.ToolName, "{\"limit\":-1}");
            Assert.Equal(RunnerOutcome.Error, invalid.Outcome);
            Assert.Equal(-32602, JsonSerializer.Deserialize<JsonElement>(invalid.Json).GetProperty("result")
                .GetProperty("structuredContent").GetProperty("protocol_error").GetProperty("code").GetInt32());
            Assert.True(client.IsConnected);
            Assert.Equal(RunnerOutcome.Ok, (await client.CallAsync(DemoReadModule.ToolName, "{\"limit\":1}")).Outcome);
            Assert.True(hostSettings.Revoke(KeyId(hostSettings)).Success);
            Assert.Equal(RunnerOutcome.Error, (await client.CallAsync(DemoReadModule.ToolName, "{}")).Outcome);
            Assert.False(client.IsConnected);
        }
        finally { await app.StopAsync(); }
    }
    [Fact]
    public async Task Real_gateway_disabled_tool_is_hidden_and_direct_call_is_denied()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var settings = Setup(port: port, demo: false);
        await using var registry = new ModuleRegistry(settings, [new(new DemoReadModule(), f => f.Demo)]);
        await using var app = McpGateway.Build(settings, registry); await app.StartAsync();
        try
        {
            using var client = new McpRunnerClient(Load());
            var connected = await client.ConnectAsync(KeyId(settings)); Assert.Equal(RunnerOutcome.Ok, connected.Outcome); Assert.Empty(connected.Tools);
            var result = await client.CallAsync(DemoReadModule.ToolName, "{}"); Assert.Equal(RunnerOutcome.Error, result.Outcome);
            Assert.Contains("MODULE_DISABLED", result.Json); Assert.NotNull(result.CorrelationId); NoSecret(result);
        }
        finally { await app.StopAsync(); }
    }
    [Fact]
    public async Task Real_gateway_rejects_wrong_bearer_from_local_profile()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var settings = Setup(port: port);
        await using var registry = new ModuleRegistry(settings, [new(new DemoReadModule(), f => f.Demo)]);
        await using var app = McpGateway.Build(settings, registry); await app.StartAsync();
        try
        {
            var local = Load(); var key = local.Desired.Keys.Single(k => k.Role == KeyRole.Client);
            Assert.True(local.SaveAndApply(local.Desired with { Keys = local.Desired.Keys.Replace(key, key with { Secret = SecretValue.Generate() }) }).Success);
            using var client = new McpRunnerClient(local);
            var result = await client.ConnectAsync(key.KeyId); Assert.Equal(RunnerOutcome.Error, result.Outcome);
            Assert.Contains("key was rejected", result.Message); Assert.False(client.IsConnected); NoSecret(result);
        }
        finally { await app.StopAsync(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
    public void Dispose()
    {
        var target = Path.GetFullPath(_path); var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1I-", StringComparison.Ordinal) && Directory.Exists(target)) Directory.Delete(target, true);
    }
}
