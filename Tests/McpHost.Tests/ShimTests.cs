using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.StdioShim;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace McpHost.Tests;

public sealed class ShimTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"synthetic-shim-test","version":"1"}}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    private const string Call = """{"jsonrpc":"2.0","id":"same-id","method":"tools/call","params":{"name":"demo.list_items","arguments":{"limit":2}}}""";
    private const string List = """{"jsonrpc":"2.0","id":7,"method":"tools/list","params":{}}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shim_matches_http_results_preserves_capabilities_and_deletes_on_eof(bool process)
    {
        await using var host = await Host.Start();
        await using var client = Client.Start(host, process);
        await client.Send(Initialize);
        var init = await client.Read();
        var directInit = await host.HttpRpc(Initialize);
        Assert.Equal(directInit.GetProperty("result").GetRawText(), init.GetProperty("result").GetRawText());
        await client.Send(Initialized);
        await host.HttpRpc(Initialized);
        await client.Send(Call);
        var viaShim = await client.Read();
        var direct = await host.HttpRpc(Call);
        Assert.Equal("same-id", viaShim.GetProperty("id").GetString());
        Assert.Equal(direct.GetProperty("result").GetProperty("structuredContent").GetRawText(),
            viaShim.GetProperty("result").GetProperty("structuredContent").GetRawText());
        await client.Send(Call.Replace("same-id", "error-id").Replace("demo.list_items", "demo.unknown"));
        var error = await client.Read();
        Assert.Equal("error-id", error.GetProperty("id").GetString());
        Assert.True(error.TryGetProperty("error", out _) || error.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
        Assert.Empty(await client.Error());
        var deleted = Assert.Single(host.Deleted);
        using var stale = await host.Send(List, host.Key, deleted);
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
    }

    [Fact]
    public async Task Selected_client_profile_works_after_shared_application_key_is_revoked()
    {
        await using var host = await Host.Start();
        Assert.True(host.Settings.Revoke(host.Key.KeyId).Success);
        await using var client = Client.Start(host, true,
            ["--config-path", host.DirectoryPath, "--key-id", host.Other.KeyId]);
        await client.Send(Initialize);
        var initialized = await client.Read();
        Assert.True(initialized.TryGetProperty("result", out _));
        await client.Send(Initialized);
        await client.Send(List);
        var tools = await client.Read();
        Assert.True(tools.GetProperty("result").GetProperty("tools").GetArrayLength() > 0);
        Assert.Equal(0, await client.Finish());
        Assert.Empty(await client.Error());
    }

    [Fact]
    public async Task Revoked_selected_profile_does_not_fall_back_to_shared_application_key()
    {
        await using var host = await Host.Start();
        Assert.True(host.Settings.Revoke(host.Other.KeyId).Success);
        await using var client = Client.Start(host, true,
            ["--config-path", host.DirectoryPath, "--key-id", host.Other.KeyId]);
        Assert.NotEqual(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
        Assert.NotEmpty(await client.Error());
    }

    [Fact]
    public async Task Two_processes_with_overlapping_ids_have_distinct_sessions_and_responses()
    {
        await using var host = await Host.Start();
        await using var first = Client.Start(host, true);
        await using var second = Client.Start(host, true);
        await Task.WhenAll(first.Send(Initialize), second.Send(Initialize));
        await Task.WhenAll(first.Read(), second.Read());
        await Task.WhenAll(first.Send(Initialized), second.Send(Initialized));
        await Task.WhenAll(first.Send(Call), second.Send(Call.Replace("\"limit\":2", "\"limit\":3")));
        var results = await Task.WhenAll(first.Read(), second.Read());
        Assert.All(results, r => Assert.Equal("same-id", r.GetProperty("id").GetString()));
        Assert.Equal(2, results[0].GetProperty("result").GetProperty("structuredContent").GetProperty("items").GetArrayLength());
        Assert.Equal(3, results[1].GetProperty("result").GetProperty("structuredContent").GetProperty("items").GetArrayLength());
        Assert.Equal(2, host.Sessions.Distinct().Count());
        Assert.Equal(0, await first.Finish());
        Assert.Equal(0, await second.Finish());
        Assert.Equal(2, host.Deleted.Distinct().Count());
        Assert.Empty(await first.RemainingOutput());
        Assert.Empty(await second.RemainingOutput());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("cli")]
    public async Task Unusable_settings_or_cli_fail_before_stdout_even_with_environment_marker(string kind)
    {
        await using var host = await Host.Start(shared: kind != "missing");
        if (kind == "corrupt") File.WriteAllText(Path.Combine(host.DirectoryPath, "settings.json"), "{SYNTH_BAD_CONFIG");
        await using var client = Client.Start(host, true, kind == "cli" ? ["--api-key=SYNTH_CLI_SECRET"] : null);
        Assert.NotEqual(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
        var error = await client.Error();
        Assert.NotEmpty(error);
        Assert.DoesNotContain("SYNTH", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Malformed_or_oversized_stdin_fails_with_pure_jsonrpc(bool oversized)
    {
        await using var host = await Host.Start();
        await using var client = Client.Start(host, false);
        await client.Send(oversized ? new string('x', 1048577) : "{SYNTH_BAD_JSON");
        var error = await client.Read();
        Assert.Equal("2.0", error.GetProperty("jsonrpc").GetString());
        Assert.Equal(oversized ? -32600 : -32700, error.GetProperty("error").GetProperty("code").GetInt32());
        Assert.NotEqual(0, await client.Finish());
        Assert.DoesNotContain("SYNTH", await client.Error());
        Assert.Empty(host.Sessions);
    }

    [Fact]
    public async Task Host_down_is_finite_and_returns_error_with_original_id()
    {
        await using var host = await Host.Start();
        await host.App.StopAsync();
        await using var client = Client.Start(host, true);
        await client.Send(Initialize);
        var response = await client.Read();
        Assert.Equal(1, response.GetProperty("id").GetInt32());
        Assert.Equal(-32000, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.NotEqual(0, await client.Finish());
        Assert.Contains("no retry", await client.Error());
    }

    [Fact]
    public async Task Revoked_shim_key_ends_bridge_but_independent_client_works()
    {
        await using var host = await Host.Start();
        await using var client = Client.Start(host, true);
        await client.Send(Initialize);
        await client.Read();
        await client.Send(Initialized);
        await client.Send(List);
        await client.Read();
        Assert.True(host.Settings.Revoke(host.Key.KeyId).Success);
        Assert.NotEqual(0, await client.Wait());
        Assert.NotEmpty(await client.Error());
        using var independent = await host.Send(Initialize, host.Other);
        Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
    }

    [Fact]
    public async Task Redirect_is_not_followed_and_bearer_never_reaches_target()
    {
        int targetHits = 0;
        await using var target = await Host.Start(handler: context =>
        {
            Interlocked.Increment(ref targetHits);
            return context.Response.WriteAsync("unexpected");
        });
        await using var host = await Host.Start(handler: context =>
        {
            context.Response.StatusCode = 307;
            context.Response.Headers.Location = $"http://127.0.0.1:{target.Port}/mcp";
            return Task.CompletedTask;
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        var error = await client.Read();
        Assert.Contains("redirect refused", error.GetProperty("error").GetProperty("message").GetString());
        Assert.NotEqual(0, await client.Finish());
        Assert.Equal(0, targetHits);
    }

    private static async Task FakeInitialize(HttpContext context)
    {
        context.Response.Headers["Mcp-Session-Id"] = "synthetic-session";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"synthetic","version":"1"}}}""");
    }

    [Fact]
    public async Task Sse_post_and_get_strip_framing_and_forward_server_request_response()
    {
        var responseReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Host.Start(handler: async context =>
        {
            if (context.Request.Method == "DELETE") { context.Response.StatusCode = 200; return; }
            if (context.Request.Method == "GET")
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync(":comment\r\nevent: message\r\nid: ignored\r\nretry: 1000\r\ndata: {\"jsonrpc\":\"2.0\",\r\ndata: \"id\":99,\"method\":\"ping\"}\r\n\r\n");
                await context.Response.Body.FlushAsync();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            if (!body.RootElement.TryGetProperty("method", out var method))
            {
                Assert.Equal(99, body.RootElement.GetProperty("id").GetInt32());
                responseReceived.TrySetResult();
                context.Response.StatusCode = 202;
            }
            else if (method.GetString() == "initialize") await FakeInitialize(context);
            else
            {
                Assert.Equal("synthetic-session", context.Request.Headers["Mcp-Session-Id"]);
                Assert.Equal("2025-11-25", context.Request.Headers["MCP-Protocol-Version"]);
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync("id: priming\ndata:\n\nevent: message\nid: ignored\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/test\"}\n\nevent: message\ndata: {\"jsonrpc\":\"2.0\",\n" +
                    "data: \"id\":\"same-id\",\"result\":{\"text\":\"Unicode Ж and escaped\\nnewline\"}}\n\n");
            }
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        await client.Read();
        var pushed = await client.Read();
        Assert.Equal(99, pushed.GetProperty("id").GetInt32());
        await client.Send("""{"jsonrpc":"2.0","id":99,"result":{}}""");
        await responseReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.Send(Call);
        Assert.Equal("notifications/test", (await client.Read()).GetProperty("method").GetString());
        var result = await client.Read();
        Assert.Equal("same-id", result.GetProperty("id").GetString());
        Assert.Equal("Unicode Ж and escaped\nnewline", result.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
    }

    [Fact]
    public async Task Cancellation_notification_bypasses_full_request_capacity_and_preserves_upstream_error()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Host.Start(limits: new() { QueueCapacity = 1 }, handler: async context =>
        {
            if (context.Request.Method == "GET") { context.Response.StatusCode = 405; return; }
            if (context.Request.Method == "DELETE") return;
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            var method = body.RootElement.GetProperty("method").GetString();
            if (method == "initialize") await FakeInitialize(context);
            else if (method == "notifications/cancelled")
            {
                Assert.Equal("same-id", body.RootElement.GetProperty("params").GetProperty("requestId").GetString());
                cancelled.TrySetResult();
                context.Response.StatusCode = 202;
            }
            else
            {
                entered.TrySetResult();
                await cancelled.Task.WaitAsync(context.RequestAborted);
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("""{"jsonrpc":"2.0","id":"same-id","error":{"code":-32800,"message":"synthetic cancellation"}}""");
            }
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        await client.Read();
        await client.Send(Call);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"same-id"}}""");
        var result = await client.Read();
        Assert.Equal("same-id", result.GetProperty("id").GetString());
        Assert.Equal(-32800, result.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("synthetic cancellation", result.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(413)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Http_failures_have_safe_errors_original_ids_and_no_retries(int status)
    {
        int requests = 0;
        await using var host = await Host.Start(handler: context =>
        {
            Interlocked.Increment(ref requests);
            context.Response.StatusCode = status;
            return context.Response.WriteAsync("SYNTH_UPSTREAM_SECRET_DIAGNOSTIC");
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        var error = await client.Read();
        Assert.Equal(1, error.GetProperty("id").GetInt32());
        Assert.Equal(-32000, error.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain("SYNTH", error.GetRawText());
        Assert.NotEqual(0, await client.Finish());
        Assert.Equal(1, requests);
        Assert.DoesNotContain("SYNTH", await client.Error());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upstream_json_and_sse_are_bounded(bool sse)
    {
        await using var host = await Host.Start(limits: new() { MaxMessageBytes = 512 }, handler: async context =>
        {
            if (context.Request.Method == "GET") { context.Response.StatusCode = 405; return; }
            if (context.Request.Method == "DELETE") return;
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            if (body.RootElement.GetProperty("method").GetString() == "initialize") await FakeInitialize(context);
            else
            {
                context.Response.ContentType = sse ? "text/event-stream" : "application/json";
                await context.Response.WriteAsync((sse ? "data: " : "") + new string('x', 513) + (sse ? "\n\n" : ""));
            }
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        await client.Read();
        await client.Send(Call);
        var result = await client.Read();
        Assert.Equal("same-id", result.GetProperty("id").GetString());
        Assert.Contains("size limit", result.GetProperty("error").GetProperty("message").GetString());
        Assert.NotEqual(0, await client.Finish());
    }

    [Fact]
    public async Task Upstream_timeout_is_finite_without_retry()
    {
        int requests = 0;
        await using var host = await Host.Start(limits: new() { DeadlineSeconds = 1 }, handler: async context =>
        {
            Interlocked.Increment(ref requests);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); } catch (OperationCanceledException) { }
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        Assert.Equal(1, (await client.Read()).GetProperty("id").GetInt32());
        Assert.NotEqual(0, await client.Finish());
        Assert.Equal(1, requests);
        Assert.Contains("timed out", await client.Error());
    }

    [Fact]
    public async Task Escaped_string_ids_match_the_same_decoded_upstream_id()
    {
        await using var host = await Host.Start();
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        await client.Read();
        await client.Send(Initialized);
        await client.Send(Call.Replace("same-id", "\\u0073ame-id"));
        Assert.Equal("same-id", (await client.Read()).GetProperty("id").GetString());
        Assert.Equal(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
    }

    [Fact]
    public async Task Request_capacity_rejects_excess_with_its_id_and_no_upstream_send()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var host = await Host.Start(limits: new() { QueueCapacity = 1 }, handler: async context =>
        {
            if (context.Request.Method == "GET") { context.Response.StatusCode = 405; return; }
            if (context.Request.Method == "DELETE") return;
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            if (body.RootElement.GetProperty("method").GetString() == "initialize") await FakeInitialize(context);
            else
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); } catch (OperationCanceledException) { }
            }
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        await client.Read();
        await client.Send(Call);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.Send(Call.Replace("same-id", "excess"));
        var error = await client.Read();
        Assert.Equal("excess", error.GetProperty("id").GetString());
        Assert.Contains("capacity", error.GetProperty("error").GetProperty("message").GetString());
        var interrupted = await client.Read();
        Assert.Equal("same-id", interrupted.GetProperty("id").GetString());
        Assert.NotEqual(0, await client.Finish());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Upstream_initialize_error_is_forwarded_without_extra_error_or_capabilities()
    {
        const string original = """{"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"synthetic initialize rejection","data":{"reason":"test"}}}""";
        await using var host = await Host.Start(handler: context =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(original);
        });
        await using var client = Client.Start(host, false);
        await client.Send(Initialize);
        Assert.Equal(original, (await client.Read()).GetRawText());
        Assert.NotEqual(0, await client.Finish());
        Assert.Empty(await client.RemainingOutput());
    }

    private sealed class Client : IAsyncDisposable
    {
        public required StreamWriter Input { get; init; }
        public required StreamReader Output { get; init; }
        public required Task<int> Exit { get; init; }
        public required Func<Task<string>> Diagnostics { get; init; }
        private Process? Process { get; init; }
        private Pipe? OutputPipe { get; init; }
        private bool _closed;

        public static Client Start(Host host, bool process, string[]? arguments = null)
        {
            arguments ??= ["--config-path", host.DirectoryPath];
            if (process)
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false)
                };
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "McpHost.StdioShim.dll"));
                foreach (var arg in arguments) start.ArgumentList.Add(arg);
                start.Environment["MCPHOST_API_KEY"] = "SYNTH_ENV_SECRET";
                var child = System.Diagnostics.Process.Start(start)!;
                var error = child.StandardError.ReadToEndAsync();
                return new Client
                {
                    Input = child.StandardInput, Output = child.StandardOutput, Process = child,
                    Exit = GetExit(child), Diagnostics = () => error
                };
            }
            var input = new Pipe(new PipeOptions(pauseWriterThreshold: 2 * 1048576, resumeWriterThreshold: 1048576));
            var output = new Pipe(new PipeOptions(pauseWriterThreshold: 2 * 1048576, resumeWriterThreshold: 1048576));
            var diagnostics = new StringWriter();
            return new Client
            {
                Input = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true },
                Output = new StreamReader(output.Reader.AsStream(), new UTF8Encoding(false)), OutputPipe = output,
                Exit = ShimApplication.RunAsync(arguments, input.Reader.AsStream(), output.Writer.AsStream(), diagnostics),
                Diagnostics = () => Task.FromResult(diagnostics.ToString())
            };
        }

        private static async Task<int> GetExit(Process process) { await process.WaitForExitAsync(); return process.ExitCode; }
        public Task Send(string message) => Input.WriteLineAsync(message).WaitAsync(TimeSpan.FromSeconds(8));
        public async Task<JsonElement> Read()
        {
            var line = await Output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(line is not null, "Shim ended before a response: " + (line is null ? await Diagnostics().WaitAsync(TimeSpan.FromSeconds(2)) : ""));
            var result = JsonSerializer.Deserialize<JsonElement>(line!);
            Assert.Equal("2.0", result.GetProperty("jsonrpc").GetString());
            return result;
        }
        public Task<int> Wait() => Exit.WaitAsync(TimeSpan.FromSeconds(10));
        public async Task<int> Finish()
        {
            if (!_closed) { _closed = true; Input.Dispose(); }
            var code = await Wait();
            if (OutputPipe is not null) await OutputPipe.Writer.CompleteAsync();
            return code;
        }
        public Task<string> RemainingOutput() => Output.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        public Task<string> Error() => Diagnostics();
        public async ValueTask DisposeAsync()
        {
            try { await Finish(); }
            finally
            {
                if (Process is { HasExited: false }) Process.Kill(entireProcessTree: true);
                Process?.Dispose();
                Output.Dispose();
            }
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        public required string DirectoryPath { get; init; }
        public required WebApplication App { get; init; }
        public required SettingsService Settings { get; init; }
        public required ApiKey Key { get; init; }
        public required ApiKey Other { get; init; }
        public required int Port { get; init; }
        public required HttpClient Http { get; init; }
        public ConcurrentQueue<string> Sessions { get; } = new();
        public ConcurrentQueue<string> Deleted { get; } = new();
        private string? _directSession;

        public static async Task<Host> Start(bool shared = true, Func<HttpContext, Task>? handler = null, RuntimeLimits? limits = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "McpHost-P1E-" + Guid.NewGuid().ToString("N"));
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var key = SettingsService.GenerateKey(shared ? KeyRole.SharedApplication : KeyRole.Client, "synthetic-client", [new("demo", Operation.Read)]);
            var other = SettingsService.GenerateKey(KeyRole.Client, "independent-client", [new("demo", Operation.Read)]);
            var store = new SettingsStore(directory);
            Assert.True(store.Save(new AppSettings
            {
                Keys = [key, other], Configuration = new()
                { Host = new() { Port = port }, Modules = new() { Demo = true }, Runtime = limits ?? new() }
            }).Success);
            var settings = new SettingsService(store);
            Assert.True(settings.Reload().Success);
            WebApplication app;
            if (handler is null)
                app = McpGateway.Build(settings, new ModuleRegistry(settings, [new(new DemoReadModule(), f => f.Demo)]));
            else
            {
                var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
                builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, port));
                builder.Services.AddRouting();
                builder.Logging.ClearProviders();
                app = builder.Build();
                app.Map("/mcp", handler);
            }
            var host = new Host
            {
                DirectoryPath = directory, App = app, Settings = settings, Key = key, Other = other, Port = port,
                Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) }
            };
            app.Use(async (context, next) =>
            {
                if (context.Request.Method == "DELETE") host.Deleted.Enqueue(context.Request.Headers["Mcp-Session-Id"].ToString());
                context.Response.OnStarting(() =>
                {
                    if (context.Response.Headers.TryGetValue("Mcp-Session-Id", out var id)) host.Sessions.Enqueue(id.ToString());
                    return Task.CompletedTask;
                });
                await next(context);
            });
            await app.StartAsync();
            return host;
        }

        public Task<HttpResponseMessage> Send(string body, ApiKey key, string? session = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret.Reveal());
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
            return Http.SendAsync(request);
        }

        public async Task<JsonElement> HttpRpc(string body)
        {
            using var response = await Send(body, Key, _directSession);
            Assert.True(response.IsSuccessStatusCode);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var values)) _directSession = values.Single();
            if (response.StatusCode == HttpStatusCode.Accepted) return default;
            var text = await response.Content.ReadAsStringAsync();
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                text = text.Split('\n').First(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await App.StopAsync(deadline.Token);
            await App.DisposeAsync();
            var target = Path.GetFullPath(DirectoryPath);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1E-", StringComparison.Ordinal))
                Directory.Delete(target, recursive: true);
        }
    }
}
