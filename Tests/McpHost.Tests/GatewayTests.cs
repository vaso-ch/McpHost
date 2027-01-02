using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace McpHost.Tests;

public sealed class GatewayTests(ITestOutputHelper output)
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"synthetic-test","version":"1"}}}""";
    private const string List = """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";
    private const string Call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"demo.list_items","arguments":{"limit":2}}}""";

    [Fact]
    public async Task OperatorCanReadRecentMcpRequestsAndResponses()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        await host.Rpc(Call);
        using var management = new SettingsHostClient(host.Settings, host.Port);
        var page = await management.ListTrafficAsync();
        Assert.True(page.Available);
        Assert.Contains(page.Items, item => item.Method == "initialize");
        Assert.Contains(page.Items, item => item.Method == "notifications/initialized");
        var call = Assert.Single(page.Items, item => item.Method == "tools/call");
        Assert.Equal("synthetic-client", call.ClientId);
        Assert.Equal(DemoReadModule.ToolName, call.Tool);
        var detail = await management.GetTrafficAsync(call.Id);
        Assert.NotNull(detail);
        Assert.Contains("\"limit\":2", detail.Request);
        Assert.Contains("structuredContent", detail.Response);
        Assert.DoesNotContain(host.Key.Secret.Reveal(), detail.Request + detail.Response);
        using var unauthorized = await host.Client.GetAsync("/admin/traffic");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    [Fact]
    public async Task TrafficLogCapturesRejectedMcpResponse()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        using var response = await host.Send(Call, host.Key.Secret.Reveal(), request =>
        {
            request.Headers.Accept.Clear();
            request.Headers.Accept.ParseAdd("text/event-stream");
        });
        Assert.Equal(HttpStatusCode.NotAcceptable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var management = new SettingsHostClient(host.Settings, host.Port);
        var call = Assert.Single((await management.ListTrafficAsync()).Items, item => item.Method == "tools/call");
        var detail = await management.GetTrafficAsync(call.Id);
        Assert.Equal(body, detail?.Response);
    }

    [Fact]
    public async Task ChecklistTrafficHidesItemsTitleAndKey()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        const string call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"telegram_user_create_checklist","arguments":{"peer_type":"user","peer_id":11,"title":"private title","items":["private item"],"idempotency_key":"private key"}}}""";
        using var response = await host.Send(call, host.Key.Secret.Reveal());
        await response.Content.ReadAsStringAsync();
        using var management = new SettingsHostClient(host.Settings, host.Port);
        var entry = Assert.Single((await management.ListTrafficAsync()).Items, item => item.Tool == TelegramUserModule.CreateChecklistTool);
        var detail = await management.GetTrafficAsync(entry.Id);
        Assert.NotNull(detail);
        Assert.Contains("[REDACTED]", detail.Request);
        Assert.DoesNotContain("private ", detail.Request + detail.Response);
    }

    [Fact]
    public async Task TelegramToolCallKeepsRequestAndResponsePayloadsInTrafficLog()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        const string call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"telegram_user_search_messages","arguments":{"peer_type":"channel","peer_id":1,"query":"private search"}}}""";
        using var response = await host.Send(call, host.Key.Secret.Reveal());
        var responseBody = await response.Content.ReadAsStringAsync();
        using var management = new SettingsHostClient(host.Settings, host.Port);
        var entry = Assert.Single((await management.ListTrafficAsync()).Items, item => item.Tool == "telegram_user_search_messages");
        var detail = await management.GetTrafficAsync(entry.Id);
        Assert.Equal(call, detail?.Request);
        Assert.Equal(responseBody, detail?.Response);
    }

    [Fact]
    public async Task Download_media_call_is_not_written_to_traffic_capture()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        const string call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"telegram_user_download_media","arguments":{"peer_type":"user","peer_id":11,"message_id":101}}}""";
        using var response = await host.Send(call, host.Key.Secret.Reveal());
        await response.Content.ReadAsStringAsync();
        using var management = new SettingsHostClient(host.Settings, host.Port);
        Assert.DoesNotContain((await management.ListTrafficAsync()).Items,
            item => item.Tool == TelegramUserModule.DownloadMediaTool);
    }

    [Fact]
    public async Task Listener_is_ipv4_loopback_and_initialize_advertises_only_tools()
    {
        await using var host = await Fixture.Start();
        var addresses = host.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        Assert.Equal($"http://127.0.0.1:{host.Port}", Assert.Single(addresses));
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(endpoint => endpoint.Port == host.Port).ToArray();
        Assert.Equal(IPAddress.Loopback, Assert.Single(listeners).Address);
        output.WriteLine("OS listener evidence: " + string.Join(", ", listeners.Select(endpoint => endpoint.ToString())));
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await socket.ConnectAsync(IPAddress.Loopback, host.Port);
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)socket.Client.RemoteEndPoint!).Address);
        var init = await host.Init();
        Assert.Equal("2025-11-25", init.GetProperty("result").GetProperty("protocolVersion").GetString());
        var capabilities = init.GetProperty("result").GetProperty("capabilities");
        Assert.Equal("tools", Assert.Single(capabilities.EnumerateObject()).Name);
        Assert.False(capabilities.GetProperty("tools").GetProperty("listChanged").GetBoolean());
        var list = await host.Rpc(List);
        var listedTool = Assert.Single(list.GetProperty("result").GetProperty("tools").EnumerateArray());
        Assert.Equal(DemoReadModule.ToolName, listedTool.GetProperty("name").GetString());
        Assert.Contains("synthetic", listedTool.GetProperty("description").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, listedTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("limit").GetProperty("minimum").GetInt32());
        var result = (await host.Rpc(Call)).GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal(2, result.GetProperty("structuredContent").GetProperty("items").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("_meta").GetProperty("correlation_id").GetString()));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong")]
    [InlineData("operator")]
    public async Task Every_request_requires_application_bearer(string kind)
    {
        await using var host = await Fixture.Start();
        await host.Init();
        var key = kind == "missing" ? null : kind == "operator" ? host.Operator.Secret.Reveal() : "SYNTH_WRONG_BEARER";
        using var response = await host.Send(List, key);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.DoesNotContain("SYNTH", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("host")]
    [InlineData("origin")]
    [InlineData("origin-case")]
    public async Task Host_and_ordinal_origin_guards_reject_mismatches(string kind)
    {
        await using var host = await Fixture.Start();
        using var response = await host.Send(Initialize, host.Key.Secret.Reveal(), request =>
        {
            if (kind == "host") request.Headers.Host = "attacker.test:" + host.Port;
            else request.Headers.Add("Origin", kind == "origin" ? "https://attacker.test" : "https://ALLOWED.test");
        });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Explicit_origin_is_allowed_and_legacy_sse_is_not_mapped()
    {
        await using var host = await Fixture.Start();
        using var response = await host.Send(Initialize, host.Key.Secret.Reveal(), request => request.Headers.Add("Origin", "https://allowed.test"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/sse");
        request.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
        using var legacy = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
    }

    [Fact]
    public async Task Telegram_handoff_admin_routes_require_operator_and_an_installed_session()
    {
        await using var host = await Fixture.Start();
        foreach (var path in new[] { "/admin/telegram/suspend", "/admin/telegram/resume" })
        {
            using var clientRequest = new HttpRequestMessage(HttpMethod.Post, path);
            clientRequest.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
            using var denied = await host.Client.SendAsync(clientRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using var operatorRequest = new HttpRequestMessage(HttpMethod.Post, path);
            operatorRequest.Headers.Authorization = new("Bearer", host.Operator.Secret.Reveal());
            using var unavailable = await host.Client.SendAsync(operatorRequest);
            Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        }
    }

    [Fact]
    public async Task Disabled_demo_is_hidden_and_direct_call_returns_business_error()
    {
        await using var host = await Fixture.Start(demo: false);
        await host.Init();
        Assert.Empty((await host.Rpc(List)).GetProperty("result").GetProperty("tools").EnumerateArray());
        var result = (await host.Rpc(Call)).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal("MODULE_DISABLED", result.GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Revocation_closes_session_and_another_key_cannot_use_it()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        using (var crossKey = await host.Send(List, host.Other.Secret.Reveal()))
            Assert.Equal(HttpStatusCode.NotFound, crossKey.StatusCode);
        Assert.True(host.Settings.Revoke(host.Key.KeyId).Success);
        using (var revoked = await host.Send(List, host.Key.Secret.Reveal()))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        using (var stolen = await host.Send(List, host.Other.Secret.Reveal()))
            Assert.Equal(HttpStatusCode.NotFound, stolen.StatusCode);
        host.Session = null;
        using var independent = await host.Send(Initialize, host.Other.Secret.Reveal());
        Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
    }

    [Fact]
    public async Task Oversized_malformed_and_invalid_params_do_not_break_host()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        using (var large = await host.Send(new string('x', 1048577), host.Key.Secret.Reveal()))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        using (var malformed = await host.Send("{SYNTH_MALFORMED", host.Key.Secret.Reveal()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.DoesNotContain("SYNTH_MALFORMED", await malformed.Content.ReadAsStringAsync());
        }
        var invalid = await host.Rpc(Call.Replace("{\"limit\":2}", "{\"limit\":-1}"));
        var invalidResult = invalid.GetProperty("result");
        Assert.True(invalidResult.GetProperty("isError").GetBoolean());
        Assert.Equal(-32602, invalidResult.GetProperty("structuredContent").GetProperty("protocol_error").GetProperty("code").GetInt32());
        using var content = JsonDocument.Parse(invalidResult.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal(invalidResult.GetProperty("structuredContent").GetRawText(), content.RootElement.GetRawText());
        var unknown = await host.Rpc(Call.Replace("demo.list_items", "unknown.tool"));
        Assert.True(unknown.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(-32602, unknown.GetProperty("result").GetProperty("structuredContent").GetProperty("protocol_error").GetProperty("code").GetInt32());
        Assert.True((await host.Rpc(List)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Session_requires_initialize_and_delete_invalidates_it()
    {
        await using var host = await Fixture.Start();
        using (var uninitialized = await host.Send(List, host.Key.Secret.Reveal()))
            Assert.Equal(HttpStatusCode.BadRequest, uninitialized.StatusCode);
        await host.Init();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        request.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
        request.Headers.Add("Mcp-Session-Id", host.Session);
        using var deleted = await host.Client.SendAsync(request);
        Assert.True(deleted.IsSuccessStatusCode);
        using var stale = await host.Send(List, host.Key.Secret.Reveal());
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
    }

    [Fact]
    public async Task Occupied_port_fails_without_fallback_and_missing_keys_fail_before_build()
    {
        await using var host = await Fixture.Start();
        await using var registry = new ModuleRegistry(host.Settings, [new(new DemoReadModule(), f => f.Demo)]);
        await using var second = McpGateway.Build(host.Settings, registry);
        await Assert.ThrowsAnyAsync<IOException>(() => second.StartAsync());
        Assert.True(host.Settings.SaveAndApply(host.Settings.Desired with { Keys = [] }).Success);
        Assert.Throws<InvalidOperationException>(() => McpGateway.Build(host.Settings, registry));
    }

    [Fact]
    public async Task Client_can_cancel_open_get_stream_and_host_remains_responsive()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
        request.Headers.Add("Mcp-Session-Id", host.Session);
        request.Headers.Accept.Add(new("text/event-stream"));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Client.SendAsync(request, cancellation.Token));
        Assert.True((await host.Rpc(List)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Chunked_body_obeys_live_limit_and_future_protocol_is_rejected()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        Assert.True(host.Settings.SaveAndApply(host.Settings.Desired with
        {
            Configuration = host.Settings.Desired.Configuration with { Runtime = new() { MaxMessageBytes = 512 } }
        }).Success);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
        request.Headers.TransferEncodingChunked = true;
        request.Content = new StringContent(new string('x', 513), Encoding.UTF8, "application/json");
        using var oversized = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var future = await host.Send(List, host.Key.Secret.Reveal(), r =>
        {
            r.Headers.Remove("MCP-Protocol-Version");
            r.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        });
        Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
        Assert.True((await host.Rpc(List)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Revocation_ends_open_stream_and_shutdown_releases_socket()
    {
        await using var host = await Fixture.Start();
        await host.Init();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Authorization = new("Bearer", host.Key.Secret.Reveal());
        request.Headers.Add("Mcp-Session-Id", host.Session);
        request.Headers.Accept.Add(new("text/event-stream"));
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var streamEnd = response.Content.ReadAsStringAsync();
        Assert.False(streamEnd.IsCompleted);
        Assert.True(host.Settings.Revoke(host.Key.KeyId).Success);
        try { await streamEnd.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (HttpRequestException) { } // Revocation may abort the active response.
        await host.App.StopAsync();
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsAnyAsync<SocketException>(() => socket.ConnectAsync(IPAddress.Loopback, host.Port));
    }

    [Fact]
    public async Task Session_capacity_is_bounded_and_excess_initialize_fails_safely()
    {
        await using var host = await Fixture.Start();
        for (int i = 0; i < McpGateway.MaximumSessions; i++)
        {
            host.Session = null;
            await host.Init();
        }
        host.Session = null;
        using var excess = await host.Send(Initialize, host.Key.Secret.Reveal());
        Assert.Equal(HttpStatusCode.TooManyRequests, excess.StatusCode);
        var body = await excess.Content.ReadAsStringAsync();
        Assert.Equal("session_limit", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.DoesNotContain(host.Key.Secret.Reveal(), body);
    }

    [Fact]
    public async Task VideoMcpReturnsOneNumberedJpegAndLogsVideoMetadata()
    {
        await using var host = await Fixture.Start(video: true);
        await host.Init();
        var catalog = (await host.Rpc(List)).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Contains(catalog,t => t.GetProperty("name").GetString() == "video_board");
        Assert.DoesNotContain(catalog,t => t.GetProperty("name").GetString()!.StartsWith("telegram_"));
        async Task<JsonElement> Invoke(string name,object arguments) =>
            (await host.Rpc(JsonSerializer.Serialize(new {jsonrpc = "2.0",id = 4,method = "tools/call",
                @params = new {name,arguments}}))).GetProperty("result");
        var created = await Invoke("video_project",new {action="create",sources=new[] {new {root_id="card"}}});
        string project = created.GetProperty("structuredContent").GetProperty("project_id").GetString()!;
        var board = await Invoke("video_board",new {project_id=project,action="test"});
        for (int i=0; i<100 && board.GetProperty("structuredContent").TryGetProperty("job_id",out var job);i++)
        {
            await Task.Delay(200);
            board = await Invoke("video_job",new {job_id=job.GetString(),action="result"});
        }
        var parts = board.GetProperty("content").EnumerateArray().ToArray();
        Assert.True(parts.Length == 2,board.GetProperty("structuredContent").ToString());
        Assert.Equal("image/jpeg",parts[1].GetProperty("mimeType").GetString());
        var jpeg = parts[1].GetProperty("data").GetBytesFromBase64();
        Assert.True(jpeg.Length > 1000 && jpeg[0] == 255 && jpeg[1] == 216 && jpeg[^1] == 217);
        Assert.DoesNotContain("4729",parts[0].GetProperty("text").GetString());
        Assert.DoesNotContain("/9j/",board.GetProperty("structuredContent").ToString());
        using var management = new SettingsHostClient(host.Settings,host.Port);
        var log=Assert.Single((await management.ListTrafficAsync()).Items,i=>i.Tool=="video_board");
        var detail=await management.GetTrafficAsync(log.Id);
        Assert.NotNull(detail);
        Assert.Contains("elapsed_ms",detail.Response);
        Assert.DoesNotContain(project,detail.Request);
        Assert.DoesNotContain("/9j/",detail.Response);
        using var control=new McpHost.Core.HostControl.HostControlClient(host.Settings,host.Port);
        var snapshot=(await control.GetStatusAsync()).Status;
        Assert.NotNull(snapshot?.History);
        Assert.Contains(snapshot.History.Points,x=>x.Module=="video" && x.Calls>0);
        var bad = await Invoke("video_board",new {project_id=project,count="1"});
        Assert.Contains("count", bad.GetRawText());
        Assert.DoesNotContain("-32602",bad.GetRawText());
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SettingsService Settings { get; init; }
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required ApiKey Key { get; init; }
        public required ApiKey Other { get; init; }
        public required ApiKey Operator { get; init; }
        public required int Port { get; init; }
        public string? Session { get; set; }

        public static async Task<Fixture> Start(bool demo = true, bool video = false, string? videoRoot = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "McpHost-P1D-" + Guid.NewGuid().ToString("N"));
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var key = SettingsService.GenerateKey(KeyRole.Client, "synthetic-client", video ?
                [new("video",Operation.Read),new("video",Operation.Write)] : [new("demo", Operation.Read)]);
            var other = SettingsService.GenerateKey(KeyRole.Client, "synthetic-other",videoRoot == null ?
                [new("demo", Operation.Read)] : [new("video",Operation.Read),new("video",Operation.Write)]);
            var op = SettingsService.GenerateKey(KeyRole.Operator);
            var store = new SettingsStore(directory);
            var card = videoRoot ?? Path.Combine(directory,"card");
            if (video && videoRoot == null)
            {
                Directory.CreateDirectory(card);
                File.WriteAllBytes(Path.Combine(card,"empty.mp4"),[]);
            }
            Assert.True(store.Save(new AppSettings
            {
                Keys = [key, other, op], Configuration = new()
                {
                    Host = new() { Port = port }, Modules = new() { Demo = demo, Video = video, WriteEnabled = video },
                    Video = video ? new() { Roots = [new("card",card)],
                        Groups = videoRoot == null ? new VideoSettings().Groups : new VideoSettings().Groups
                            .Add(key.ClientId,"test-group").Add(other.ClientId,"test-group") } : new(),
                    Security = new() { AllowedOrigins = ["https://allowed.test"] }
                }
            }).Success);
            var settings = new SettingsService(store);
            Assert.True(settings.Reload().Success);
            var registry = new ModuleRegistry(settings, [new(new DemoReadModule(), f => f.Demo),
                new(new VideoModule(settings), f => f.Video)]);
            var app = McpGateway.Build(settings, registry);
            await app.StartAsync();
            return new Fixture
            {
                DirectoryPath = directory, Settings = settings, App = app, Port = port, Key = key, Other = other, Operator = op,
                Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) }
            };
        }

        public Task<HttpResponseMessage> Send(string body, string? secret, Action<HttpRequestMessage>? modify = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (secret is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", McpGateway.ProtocolVersion);
            if (Session is not null) request.Headers.Add("Mcp-Session-Id", Session);
            modify?.Invoke(request);
            return Client.SendAsync(request);
        }

        public async Task<JsonElement> Init(ApiKey? client=null)
        {
            Session=null;
            using var response = await Send(Initialize, (client??Key).Secret.Reveal());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Session = response.Headers.GetValues("Mcp-Session-Id").Single();
            var result = await Read(response);
            using var initialized = await Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", (client??Key).Secret.Reveal());
            Assert.Equal(HttpStatusCode.Accepted, initialized.StatusCode);
            return result;
        }

        public async Task<JsonElement> Rpc(string body,ApiKey? client=null)
        {
            using var response = await Send(body, (client??Key).Secret.Reveal());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await Read(response);
        }

        private static async Task<JsonElement> Read(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                text = text.Split('\n').First(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await App.StopAsync(deadline.Token);
            await App.DisposeAsync();
            var target = Path.GetFullPath(DirectoryPath);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1D-", StringComparison.Ordinal))
                Directory.Delete(target, recursive: true);
        }
    }
}
