using McpHost.Core.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace McpHost;

public static class McpGateway
{
    public const string ProtocolVersion = "2025-11-25";
    public const int MaximumSessions = 128;
    public const int MaximumRequests = 128;

    public static WebApplication Build(SettingsService settings, ModuleRegistry registry, TelegramSessionManager? telegram = null)
    {
        if (!settings.CanStartListener || SettingsValidation.Validate(settings.Current) != SettingsError.None)
            throw new InvalidOperationException("Listener startup is disabled.");
        var host = settings.Current.Configuration.Host;
        var traffic = new McpTrafficStore(settings.StorageDirectory);
        var trafficFailure = 0;
        // Empty builder intentionally excludes environment/JSON Kestrel endpoint overrides.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new SafeLoggerProvider(settings.Diagnostics));
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, host.Port);
            options.Limits.MaxRequestBodySize = 1048576;
            options.Limits.MaxConcurrentConnections = 256;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = HostLifecycle.ShutdownBudget);
        builder.Services.AddSingleton<HostLifecycle>();
        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<SessionBindings>();
        builder.Services.AddSingleton<ISessionDirectory>(services => services.GetRequiredService<SessionBindings>());
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(registry);
        builder.Services.AddHostedService<GatewayLifetime>();
        builder.Services.AddMcpServer(options =>
        {
            options.ProtocolVersion = ProtocolVersion;
            options.ServerInfo = new() { Name = "McpHost", Version = "1.0.0" };
            options.Capabilities = new() { Tools = new() { ListChanged = false } };
            options.InitializationTimeout = TimeSpan.FromSeconds(15);
        }).WithMessageFilters(filters => filters.AddOutgoingFilter(next => (context, token) =>
        {
            // SDK 2.2.0 adds logging unconditionally. Narrow its initialize advertisement.
            if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result } &&
                result["protocolVersion"] is not null && result["capabilities"] is JsonObject capabilities)
                capabilities.Remove("logging");
            return next(context, token);
        })).WithHttpTransport(options =>
        {
#pragma warning disable MCP9004, MCP9006, MCPEXP002 // Deliberate pinned Stateful profile; see ADR 0004.
            options.SessionMode = HttpServerSessionMode.Stateful;
            options.IdleTimeout = TimeSpan.FromMinutes(30);
            options.EnableLegacySse = false;
            options.MaxIdleSessionCount = MaximumSessions;
            options.PerSessionExecutionContext = false;
            options.RunSessionHandler = (http, server, token) =>
                http.RequestServices.GetRequiredService<SessionBindings>().RunAsync(http, server, token);
#pragma warning restore MCP9004, MCP9006, MCPEXP002
        }).WithListToolsHandler((request, token) =>
        {
            var http = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
            var context = registry.Authenticate(Bearer(http), cancellationToken: token);
            return ValueTask.FromResult(new ListToolsResult
            {
                Tools = registry.ListTools(context).Select(tool => new Tool
                {
                    Name = tool.Name,
                    Description = tool.SelfDescription,
                    InputSchema = JsonSerializer.Deserialize<JsonElement>(tool.InputSchema),
                    OutputSchema = JsonSerializer.Deserialize<JsonElement>(tool.OutputSchema)
                }).ToList()
            });
        }).WithCallToolHandler(async (request, token) =>
        {
            var http = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
            var context = registry.Authenticate(Bearer(http), cancellationToken: token);
            var tick = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await registry.ExecuteAsync(request.Params!.Name,
                JsonSerializer.Serialize(request.Params.Arguments ?? new Dictionary<string, JsonElement>()), context);
            if (request.Params.Name.StartsWith("video_",StringComparison.OrdinalIgnoreCase))
                http.Items[typeof(VideoModule)] = JsonSerializer.Serialize(new
                {
                    isError=result.IsError, correlation_id=result.CorrelationId, code = result.Error?.Code.ToString(), reason=result.Error?.Reason,
                    elapsed_ms=(long)System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds,
                    result=new { structuredContent=new { summary=result.Error?.Reason ?? result.Error?.Code.ToString() ??
                        (result.Data is { ValueKind:JsonValueKind.Object } state && state.TryGetProperty("phase",out var current)
                            ? current.GetString() : "OK") } },
                    job_id = result.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("job_id",out var id) ? id.GetString() : null,
                    phase = result.Data is { ValueKind: JsonValueKind.Object } js && js.TryGetProperty("phase",out var phase) ? phase.GetString() : null,
                    image_bytes = result.Jpeg?.Length, response_bytes = result.ToJsonBytes().Length
                });
            // Registry validation failures are ordinary tools/call errors; avoid a first-chance exception in the debugger.
            var data = result.IsError ? JsonNode.Parse(result.ToJsonBytes()) : JsonNode.Parse(result.Data!.Value.GetRawText());
            return new CallToolResult
            {
                IsError = result.IsError,
                StructuredContent = JsonSerializer.SerializeToElement(data),
                Content = result.Jpeg is { } jpeg
                    ? [new TextContentBlock { Text = data!.ToJsonString() }, ImageContentBlock.FromBytes(jpeg, result.IsPng ? "image/png" : "image/jpeg")]
                    : [new TextContentBlock { Text = data!.ToJsonString() }],
                Meta = new JsonObject { ["correlation_id"] = result.CorrelationId }
            };
        });
        var app = builder.Build();
        var sessions = app.Services.GetRequiredService<SessionBindings>();
        var lifecycle = app.Services.GetRequiredService<HostLifecycle>();
        registry.TelegramBot?.SetHostStart(lifecycle.StartedAt);
        app.Lifetime.ApplicationStarted.Register(() => { lifecycle.Ready(); settings.Diagnostics.Log(DiagnosticCode.HostStarted); });
        app.Lifetime.ApplicationStopping.Register(lifecycle.BeginStopping);
        app.Lifetime.ApplicationStopped.Register(() => { lifecycle.Stopped(); settings.Diagnostics.Log(DiagnosticCode.HostStopped); });
        var admission = new SemaphoreSlim(MaximumRequests);
        var managementAdmission = new SemaphoreSlim(16);
        app.Lifetime.ApplicationStopped.Register(admission.Dispose);
        app.Lifetime.ApplicationStopped.Register(managementAdmission.Dispose);
        app.Use(async (http, next) =>
        {
            var path = http.Request.Path.Value?.TrimEnd('/') ?? "";
            bool isMcp = path.Equals(host.Path, StringComparison.OrdinalIgnoreCase);
            bool isStatus = path.Equals("/status", StringComparison.OrdinalIgnoreCase);
            bool isAdmin = path.Equals("/admin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/admin/", StringComparison.OrdinalIgnoreCase);
            var gate = isMcp ? admission : managementAdmission;
            if (!await gate.WaitAsync(0, http.RequestAborted)) { http.Response.StatusCode = 429; return; }
            IDisposable? work = null;
            ResponseCaptureStream? capture = null;
            Stream? originalResponse = null;
            string requestText = "", clientId = "", method = http.Request.Method, tool = "";
            try
            {
                var bearer = Bearer(http);
                AuthenticatedKey? key;
                if (isStatus)
                {
                    // Always perform both existing fixed-time authentication loops.
                    var application = settings.Authenticate(bearer, forAdministration: false);
                    var administration = settings.Authenticate(bearer, forAdministration: true);
                    key = application ?? administration;
                }
                else key = settings.Authenticate(bearer, forAdministration: isAdmin);
                if (key is null) { settings.Diagnostics.AuthenticationFailed(); await Reject(http, 401); return; }
                clientId = key.ClientId;
                if (isStatus) http.Items[typeof(KeyRole)] = key.Role;
                var authority = http.Request.Host;
                if (!string.Equals(authority.Host, "127.0.0.1", StringComparison.Ordinal) ||
                    (authority.Port ?? 80) != host.Port) { await Reject(http, 403); return; }
                var origins = http.Request.Headers.Origin;
                if (origins.Count > 1 || !settings.Current.Configuration.Security.AllowsOrigin(origins.Count == 0 ? null : origins.ToString()))
                { await Reject(http, 403); return; }
                if (isMcp)
                {
                    work = lifecycle.Enter(!HttpMethods.IsGet(http.Request.Method));
                    if (work is null) { await Reject(http, 503); return; }
                }
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, key.KeyId)], "Bearer"));
                var session = http.Request.Headers["Mcp-Session-Id"];
                CancellationToken sessionToken = default;
                if (isMcp && (session.Count > 1 || (session.Count == 1 && !sessions.TryGetCancellation(session.ToString(), key.KeyId, out sessionToken))))
                { await Reject(http, 404); return; }
                using var sessionAbort = sessionToken.Register(http.Abort);
                var version = http.Request.Headers["MCP-Protocol-Version"];
                if (isMcp && version.Count > 0 && version.ToString() != ProtocolVersion) { await Reject(http, 400); return; }
                var limit = settings.Current.Configuration.Runtime.MaxMessageBytes;
                if (http.Request.ContentLength > limit) { await Reject(http, 413); return; }
                // Bound chunked bodies as well; never spill request bodies to disk.
                using var body = new MemoryStream();
                var buffer = new byte[8192];
                while (true)
                {
                    var read = await http.Request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - (int)body.Length)), http.RequestAborted);
                    if (read == 0) break;
                    body.Write(buffer, 0, read);
                    if (body.Length > limit) { await Reject(http, 413); return; }
                }
                if (isMcp && HttpMethods.IsPost(http.Request.Method))
                {
                    body.Position = 0;
                    using var document = await JsonDocument.ParseAsync(body, cancellationToken: http.RequestAborted);
                    if (document.RootElement.ValueKind != JsonValueKind.Object) { await Reject(http, 400); return; }
                    if (document.RootElement.TryGetProperty("method", out var rpcMethod) && rpcMethod.ValueKind == JsonValueKind.String)
                        method = rpcMethod.GetString() ?? method;
                    if (document.RootElement.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
                        parameters.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                        tool = name.GetString() ?? "";
                }
                bool videoCall = tool.StartsWith("video_", StringComparison.OrdinalIgnoreCase);
                if (isMcp && videoCall)
                {
                    // Capture a summary only. Raw media, GPS, private paths and speech never enter the spool.
                    requestText = JsonSerializer.Serialize(new { tool, request_bytes = body.Length, arguments = "[REDACTED]" });
                    capture = traffic.BeginCapture(Stream.Null);
                }
                if (isMcp && body.Length > 0 && !videoCall)
                    requestText = tool == TelegramUserModule.CreateChecklistTool
                        ? """{"name":"telegram_user_create_checklist","arguments":"[REDACTED]"}"""
                        : Encoding.UTF8.GetString(body.ToArray());
                // A media result contains the original filename. Do not spill it into traffic capture.
                if (isMcp && tool != TelegramUserModule.DownloadMediaTool && !tool.StartsWith("video_", StringComparison.OrdinalIgnoreCase))
                {
                    originalResponse = http.Response.Body;
                    capture = traffic.BeginCapture(originalResponse);
                    if (capture is not null) http.Response.Body = capture;
                }
                using var reservation = isMcp && session.Count == 0 && HttpMethods.IsPost(http.Request.Method) ? sessions.Reserve() : null;
                if (isMcp && session.Count == 0 && HttpMethods.IsPost(http.Request.Method) && reservation is null)
                {
                    settings.Diagnostics.Log(DiagnosticCode.SessionLimit);
                    http.Response.StatusCode = 429;
                    http.Response.ContentType = "application/json";
                    await http.Response.WriteAsync("{\"reason\":\"session_limit\"}");
                    return;
                }
                http.Items[typeof(SessionBindings)] = reservation;
                body.Position = 0;
                var originalBody = http.Request.Body;
                try { http.Request.Body = body; await next(http); }
                finally { http.Request.Body = originalBody; }
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
            catch (BadHttpRequestException error) { settings.Diagnostics.Log(DiagnosticCode.HttpFailure, error); if (!http.Response.HasStarted) await Reject(http, error.StatusCode == 413 ? 413 : 400); }
            catch (JsonException error) { settings.Diagnostics.Log(DiagnosticCode.HttpFailure, error); if (!http.Response.HasStarted) await Reject(http, 400); }
            catch (Exception error) { settings.Diagnostics.Log(DiagnosticCode.HttpFailure, error); if (!http.Response.HasStarted) await Reject(http, 503); else http.Abort(); }
            finally
            {
                if (capture is not null)
                {
                    if (originalResponse is not null) http.Response.Body = originalResponse;
                    else capture.Write(Encoding.UTF8.GetBytes(http.Items[typeof(VideoModule)] as string ?? """{"status":"no_result"}"""));
                    var saved = tool.StartsWith("telegram_bot_",StringComparison.Ordinal) ||
                        traffic.Append(clientId, method, tool, requestText, http.Response.StatusCode, capture);
                    if (saved) Interlocked.Exchange(ref trafficFailure, 0);
                    else if (Interlocked.Exchange(ref trafficFailure, 1) == 0) settings.Diagnostics.Log(DiagnosticCode.TrafficUnavailable);
                    capture.Dispose();
                }
                else if (isMcp && tool != TelegramUserModule.DownloadMediaTool && !tool.StartsWith("video_", StringComparison.OrdinalIgnoreCase) &&
                    clientId.Length > 0 && Interlocked.Exchange(ref trafficFailure, 1) == 0)
                    settings.Diagnostics.Log(DiagnosticCode.TrafficUnavailable);
                work?.Dispose(); gate.Release();
            }
        });
        app.MapGet("/admin/traffic", (int? offset, int? pageSize) =>
            offset is < 0 || pageSize is < 1 or > 100 ? Results.BadRequest() :
                Results.Json(traffic.List(offset ?? 0, pageSize ?? 50)));
        app.MapGet("/admin/traffic/{id}", (string id) =>
            traffic.Get(id) is { } detail ? Results.Json(detail) : Results.NotFound());
        app.MapGet("/admin/sessions", () => Results.Json(sessions.ListSessions()));
        app.MapPost("/admin/settings/reload", async (HttpContext http) =>
        {
            using var change = lifecycle.Enter(true);
            if (change is null) return Results.StatusCode(503);
            var result = settings.Reload();
            if (result.Success) await registry.RefreshAsync(http.RequestAborted);
            return Results.Json(new { result.Success, result.Error, result.RestartRequired, result.NotificationFailed });
        });
        app.MapPost("/admin/telegram/resume", async (HttpContext http) =>
        {
            using var change = lifecycle.Enter(true);
            if (change is null) return Results.StatusCode(503);
            if (telegram is null || !settings.Current.Configuration.Modules.TelegramUser) return Results.StatusCode(409);
            await telegram.ResumeAsync(http.RequestAborted);
            return Results.Json(new { connected = telegram.Status.State == "connected" });
        });
        app.MapPost("/admin/telegram/suspend", async (HttpContext http) =>
        {
            using var change = lifecycle.Enter(true);
            if (change is null) return Results.StatusCode(503);
            if (telegram is null) return Results.StatusCode(409);
            await telegram.SuspendAsync(http.RequestAborted);
            return Results.Json(new { suspended = true });
        });
        app.MapGet("/status", (HttpContext http) => Results.Json(lifecycle.Snapshot(settings, registry, telegram?.Status, http.Items[typeof(KeyRole)] is KeyRole.Operator)));
        app.MapPost("/admin/stop", (HttpContext http) =>
        {
            lifecycle.BeginStopping();
            // Flush acknowledgement before asking the host to close its listener.
            http.Response.OnCompleted(() => { app.Lifetime.StopApplication(); return Task.CompletedTask; });
            return Results.Json(new { status = "stopping" }, statusCode: 202);
        });
        app.MapMcp(host.Path);
        return app;
    }

    internal static string? Bearer(HttpContext http)
    {
        var values = http.Request.Headers.Authorization;
        if (values.Count != 1) return null;
        var text = values.ToString();
        return text.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? text[7..] : null;
    }

    private static Task Reject(HttpContext http, int status)
    {
        http.Response.StatusCode = status;
        if (status == 413) http.Response.Headers.Connection = "close";
        return http.Response.WriteAsync("Request rejected.");
    }

    private sealed class GatewayLifetime(ModuleRegistry registry, SessionBindings sessions, HostLifecycle lifecycle) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken token) => Task.CompletedTask;
        public async Task StartAsync(CancellationToken token)
        {
            try { await registry.InitializeAsync(token); }
            catch { lifecycle.Faulted(); throw; }
        }
        public async Task StoppingAsync(CancellationToken token)
        {
            await lifecycle.DrainAsync(token);
            sessions.Close();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, lifecycle.ShutdownToken);
            await registry.DisposeAsync(budget.Token);
        }
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken token) { lifecycle.Stopped(); return Task.CompletedTask; }
    }
}
