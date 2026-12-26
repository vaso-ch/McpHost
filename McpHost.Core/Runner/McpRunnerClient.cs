using McpHost.Core.Diagnostics;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Runner;

public enum RunnerOutcome { Ok, Error, Cancelled, InvalidArguments }
public sealed record RunnerProfile(string KeyId, string Label) { public override string ToString() => Label; }
public sealed record RunnerTool(string Name, string? Description, string InputSchema)
{
    public string Label => string.IsNullOrEmpty(Description) ? Name : Name + " — " + Description;
    public override string ToString() => nameof(RunnerTool);
}
public sealed record RunnerResult(RunnerOutcome Outcome, string Message, string Json, string? CorrelationId,
    TimeSpan Elapsed, ImmutableArray<RunnerTool> Tools)
{
    public override string ToString() => nameof(RunnerResult);
}

/// <summary>Native HTTP MCP client. No registry access, automatic retries, history or disk writes.</summary>
public sealed class McpRunnerClient : IDisposable
{
    public const string ProtocolVersion = "2025-11-25";
    private const int MaximumBytes = 1048576;
    private readonly SettingsService _settings;
    private readonly Func<int?> _activePort;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _operation = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private CancellationTokenSource _sessionLifetime = new();
    private string? _session, _keyId, _stamp;
    private int _port;
    private long _id;
    private bool _disposed;
    private ImmutableArray<RunnerTool> _tools = [];
    public bool IsConnected { get { lock (_sync) return _session is not null; } }
    public ImmutableArray<RunnerTool> Tools { get { lock (_sync) return _tools; } }
    public event Action? Invalidated;

    public McpRunnerClient(SettingsService settings, Func<int?>? activePort = null, HttpMessageHandler? handler = null)
    {
        _settings = settings; _activePort = activePort ?? (() => null);
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
        _settings.SettingsChanged += SettingsChanged;
        _settings.KeyRevoked += KeyRevoked;
    }
    public bool RefreshSettings()
    {
        if (_disposed) return false;
        if (!_settings.Reload().Success) { Invalidate(); return false; }
        SettingsChanged(); // Also checks expiry and the active port, even with no persisted change.
        return true;
    }
    public ImmutableArray<RunnerProfile> Profiles => _settings.Current.Keys.Where(ActiveApplication)
        .OrderByDescending(k => _settings.Current.Configuration.Modules.TelegramUser &&
            k.Scopes.Any(scope => scope.ModuleId == "telegram_user" && scope.Operation == Operation.Read))
        .ThenByDescending(k => _settings.Current.Configuration.Modules.Demo &&
            k.Scopes.Any(scope => scope.ModuleId == "demo" && scope.Operation == Operation.Read))
        .Select(k => new RunnerProfile(k.KeyId, Clean($"{k.DisplayName ?? k.ClientId} · {k.Role} · {k.KeyId[^Math.Min(8, k.KeyId.Length)..]}"))).ToImmutableArray();
    private static bool ActiveApplication(ApiKey key) => key.Role != KeyRole.Operator && !key.Revoked &&
        (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow);
    private ApiKey? SelectedKey() => _settings.Current.Keys.FirstOrDefault(k => k.KeyId == _keyId && ActiveApplication(k));
    private int EffectivePort => _activePort() ?? _settings.Desired.Configuration.Host.Port;
    // Secrets are omitted from this metadata stamp. SettingsService.KeyRevoked detects replacement of secret material.
    private string Stamp() => JsonSerializer.Serialize(new { Settings = _settings.Desired, Keys = _settings.Current.Keys });
    private void KeyRevoked(KeyRevocation change) { if (_keyId is not null) Invalidate(); }
    private void SettingsChanged()
    {
        lock (_sync)
        {
            if (_keyId is null || (_stamp == Stamp() && _port == EffectivePort && SelectedKey() is not null)) return;
        }
        Invalidate();
    }
    private void Invalidate()
    {
        bool notify;
        lock (_sync)
        {
            notify = _keyId is not null;
            _session = null; _keyId = null; _stamp = null; _tools = [];
            _sessionLifetime.Cancel();
        }
        if (notify && !_disposed) Invalidated?.Invoke();
    }
    public Task<RunnerResult> ConnectAsync(string keyId, CancellationToken token = default) => Run(async ct =>
    {
        if (!RefreshSettings()) throw new RunnerFailure("Settings are unavailable. Reconfigure in Settings.");
        if (IsConnected) throw new RunnerFailure("Disconnect before connecting another session.");
        if (!_settings.Current.Keys.Any(k => k.KeyId == keyId && ActiveApplication(k)))
            throw new RunnerFailure("Select an active application/client profile. Operator keys cannot run tools.");
        lock (_sync)
        {
            _sessionLifetime.Dispose(); _sessionLifetime = new();
            _keyId = keyId; _stamp = Stamp(); _port = EffectivePort;
        }
        if (_port is < 1 or > 65535) throw new RunnerFailure("The configured loopback port is invalid.");
        var init = await Rpc("initialize", new { protocolVersion = ProtocolVersion, capabilities = new { }, clientInfo = new { name = "McpHost.Runner", version = "1" } }, ct, initialize: true);
        if (!init.TryGetProperty("result", out var result) || !result.TryGetProperty("protocolVersion", out var version) || version.GetString() != ProtocolVersion || !IsConnected)
            throw new RunnerFailure("The host did not establish the supported MCP session. Reconnect.");
        await SendNotification("notifications/initialized", ct);
        return await Catalog(ct);
    }, token, connecting: true);

    public Task<RunnerResult> ListToolsAsync(CancellationToken token = default) => Run(async ct =>
    { RequireSession(); return await Catalog(ct); }, token);

    public Task<RunnerResult> CallAsync(string toolName, string argumentsJson, CancellationToken token = default) => Run(async ct =>
    {
        if (!TryArguments(argumentsJson, out var args, out var error)) return Result(RunnerOutcome.InvalidArguments, error);
        if (ContainsSecret(args) || ContainsSecret(JsonSerializer.SerializeToElement(toolName)))
            return Result(RunnerOutcome.InvalidArguments, "API keys must not appear in tool names or arguments. Remove the key and retry.");
        if (string.IsNullOrWhiteSpace(toolName) || toolName.Length > 256) return Result(RunnerOutcome.InvalidArguments, "Select a valid tool name.");
        RequireSession();
        var response = await Rpc("tools/call", new { name = toolName, arguments = args }, ct);
        var safe = Sanitize(response);
        bool failed = response.TryGetProperty("error", out _) ||
            (response.TryGetProperty("result", out var value) && value.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True);
        return new(failed ? RunnerOutcome.Error : RunnerOutcome.Ok,
            failed ? "The host rejected the call or the tool returned an error. Review the JSON response and current policy." : "Call completed.",
            JsonSerializer.Serialize(safe, new JsonSerializerOptions { WriteIndented = true }), Correlation(safe), TimeSpan.Zero, Tools);
    }, token);

    public static bool TryArguments(string text, out JsonElement arguments, out string error)
    {
        arguments = default; error = "";
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) { error = "Arguments exceed the 1 MiB message limit."; return false; }
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { error = "Arguments must be a JSON object."; return false; }
            arguments = document.RootElement.Clone(); return true;
        }
        catch (JsonException ex)
        { error = $"Invalid JSON at line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}. Check quotes, commas and brackets."; return false; }
    }
    private void RequireSession()
    {
        if (!RefreshSettings() || !IsConnected) throw new RunnerFailure("The session is disconnected or settings changed. Connect again before running tools.");
    }
    private async Task<RunnerResult> Catalog(CancellationToken token)
    {
        var tools = ImmutableArray.CreateBuilder<RunnerTool>();
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 0; page < 32; page++)
        {
            var response = await Rpc("tools/list", cursor is null ? new { } : (object)new { cursor }, token);
            if (!response.TryGetProperty("result", out var result) || !result.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new RunnerFailure("The host did not return a valid tool catalog. Reconnect and check policy.");
            foreach (var raw in list.EnumerateArray())
            {
                if (tools.Count >= 256 || !raw.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    !raw.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw new RunnerFailure("The tool catalog is invalid or exceeds the runner limit.");
                var safe = Sanitize(raw);
                tools.Add(new(safe.GetProperty("name").GetString()!, safe.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String ? description.GetString() : null,
                    safe.GetProperty("inputSchema").GetRawText()));
            }
            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (string.IsNullOrEmpty(cursor))
            {
                lock (_sync) { if (_keyId is null) throw new RunnerFailure("Settings changed. Connect again."); _tools = tools.ToImmutable(); }
                return Result(RunnerOutcome.Ok, tools.Count == 0 ? EmptyCatalogMessage() : "Connected. Tool catalog refreshed.");
            }
            if (!cursors.Add(cursor)) break;
        }
        throw new RunnerFailure("The tool catalog pagination limit was reached.");
    }
    private string EmptyCatalogMessage()
    {
        var key = SelectedKey();
        if (_settings.Current.Configuration.Modules.TelegramUser &&
            key?.Scopes.Any(scope => scope.ModuleId == "telegram_user" && scope.Operation == Operation.Read) == false)
            return "Connected, but this profile lacks telegram_user:read. Select the local-telegram-user profile or add the read scope in Settings.";
        if (_settings.Current.Configuration.Modules.Demo &&
            key?.Scopes.Any(scope => scope.ModuleId == "demo" && scope.Operation == Operation.Read) == false)
            return "Connected, but this profile lacks demo:read. Select the local-demo profile or add demo:read in Settings.";
        return "Connected. No tools are permitted by the current profile and module policy.";
    }
    private async Task<RunnerResult> Run(Func<CancellationToken, Task<RunnerResult>> action, CancellationToken token, bool connecting = false)
    {
        if (_disposed) return Result(RunnerOutcome.Error, "The runner is closed.");
        if (!await _operation.WaitAsync(0, CancellationToken.None)) return Result(RunnerOutcome.Error, "Another runner operation is still in progress.");
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.Current.Configuration.Runtime.DeadlineSeconds + 4, 5, 3604)));
            var result = await action(deadline.Token);
            return result with { Elapsed = Stopwatch.GetElapsedTime(started) };
        }
        catch (OperationCanceledException)
        {
            var cancelled = token.IsCancellationRequested || _lifetime.IsCancellationRequested;
            var changed = !_disposed && _keyId is null;
            Invalidate();
            return Result(cancelled ? RunnerOutcome.Cancelled : RunnerOutcome.Error, cancelled
                ? "Cancelled. The request was interrupted; cancellation does not guarantee rollback. Connect again before another call."
                : changed ? "Settings or session changed. Connect again." : "The MCP request timed out. Its outcome may be unknown. Connect again; no call was retried.") with { Elapsed = Stopwatch.GetElapsedTime(started) };
        }
        catch (RunnerFailure failure) { Invalidate(); return Result(RunnerOutcome.Error, failure.Message) with { Elapsed = Stopwatch.GetElapsedTime(started) }; }
        catch (HttpRequestException error) { _settings.Diagnostics.Log(DiagnosticCode.RunnerFailure, error); Invalidate(); return Result(RunnerOutcome.Error, "The host is unavailable or the connection was interrupted. Check host status and reconnect. No call was retried.") with { Elapsed = Stopwatch.GetElapsedTime(started) }; }
        catch (Exception error) { _settings.Diagnostics.Log(DiagnosticCode.RunnerFailure, error); Invalidate(); return Result(RunnerOutcome.Error, "The MCP response could not be processed. Reconnect and check host status.") with { Elapsed = Stopwatch.GetElapsedTime(started) }; }
        finally { if (connecting && !IsConnected) Invalidate(); _operation.Release(); }
    }
    private RunnerResult Result(RunnerOutcome outcome, string message) => new(outcome, message, "", null, TimeSpan.Zero, Tools);

    private async Task<JsonElement> Rpc(string method, object parameters, CancellationToken token, bool initialize = false)
    {
        long id = Interlocked.Increment(ref _id);
        var body = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = parameters });
        var (response, session) = await Send(body, id, token);
        if (initialize)
        {
            if (string.IsNullOrEmpty(session) || session.Length > 256 || session.Any(c => c <= 32 || c > 126)) throw new RunnerFailure("The host did not return a valid MCP session.");
            lock (_sync) { if (_keyId is null) throw new RunnerFailure("Settings changed. Connect again."); _session = session; }
        }
        return response;
    }
    private async Task SendNotification(string method, CancellationToken token)
        => await Send(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method }), null, token);
    private async Task<(JsonElement Body, string? Session)> Send(byte[] body, long? id, CancellationToken token)
    {
        if (body.Length > Math.Min(MaximumBytes, _settings.Current.Configuration.Runtime.MaxMessageBytes)) throw new RunnerFailure("The request exceeds the configured MCP message limit.");
        ApiKey key; string? session; int port; CancellationTokenSource linked;
        lock (_sync)
        {
            key = SelectedKey() ?? throw new RunnerFailure("The selected application key is unavailable. Reconnect with an active profile.");
            session = _session; port = _port;
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, _sessionLifetime.Token);
        }
        using (linked)
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp"))
        {
            request.Content = new ByteArrayContent(body); request.Content.Headers.ContentType = new("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret.Reveal());
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
            if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                if (response.StatusCode != (id is null ? HttpStatusCode.Accepted : HttpStatusCode.OK)) throw new RunnerFailure(HttpFailure(response.StatusCode));
                if (id is null) return (default, null);
                var bytes = await ReadBounded(response.Content, linked.Token);
                JsonElement json;
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream") json = ReadSse(bytes, id.Value);
                else if (response.Content.Headers.ContentType?.MediaType == "application/json") json = JsonSerializer.Deserialize<JsonElement>(bytes);
                else throw new RunnerFailure("The host returned an unsupported MCP response type.");
                if (!Matches(json, id.Value)) throw new RunnerFailure("The host returned an invalid MCP response or request ID.");
                var newSession = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.SingleOrDefault() : null;
                if (session is not null && newSession is not null && session != newSession) throw new RunnerFailure("The MCP session changed. Connect again.");
                return (json, newSession);
            }
            finally { request.Headers.Authorization = null; }
        }
    }
    private static string HttpFailure(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized => "The application key was rejected or revoked. Reconnect with an active client profile.",
        HttpStatusCode.Forbidden => "Host or Origin policy rejected the request. Check local settings.",
        HttpStatusCode.NotFound => "The MCP session or endpoint is no longer available. Connect again.",
        HttpStatusCode.RequestEntityTooLarge => "The request exceeds the host message limit.",
        HttpStatusCode.TooManyRequests => "The host is busy or its session limit was reached. Disconnect unused clients and reconnect.",
        HttpStatusCode.BadRequest => "The host rejected the MCP message or protocol version. Reconnect and check arguments.",
        _ => "The host could not accept the MCP request. Check host status and reconnect."
    };
    private static async Task<byte[]> ReadBounded(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaximumBytes) throw new RunnerFailure("The MCP response exceeds the runner message limit.");
        await using var input = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            int count = await input.ReadAsync(buffer, token);
            if (count == 0) return output.ToArray();
            if (output.Length + count > MaximumBytes) throw new RunnerFailure("The MCP response exceeds the runner message limit.");
            output.Write(buffer, 0, count);
        }
    }
    private static JsonElement ReadSse(byte[] bytes, long id)
    {
        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var frame in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var data = string.Join("\n", frame.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line[5..].StartsWith(' ') ? line[6..] : line[5..]));
            if (data.Length == 0) continue;
            var message = JsonSerializer.Deserialize<JsonElement>(data);
            if (Matches(message, id)) return message;
        }
        throw new RunnerFailure("The host stream ended without the matching MCP response.");
    }
    private static bool Matches(JsonElement json, long id) => json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty("jsonrpc", out var version) && version.ValueKind == JsonValueKind.String && version.GetString() == "2.0" &&
        json.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var actual) && actual == id &&
        (json.TryGetProperty("result", out _) ^ json.TryGetProperty("error", out _));

    // Defense at the display boundary only; no diagnostic scanning/history pipeline is introduced.
    private SecretSanitizer Sanitizer => _settings.Diagnostics.Sanitizer;
    private string Clean(string value) => Sanitizer.Text(value);
    private bool ContainsSecret(JsonElement value) => Sanitizer.ContainsKnownSecret(value);
    private JsonElement Sanitize(JsonElement value) => Sanitizer.Json(value);
    private static string? Correlation(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in json.EnumerateObject())
        {
            if (property.Name == "correlation_id" && property.Value.ValueKind == JsonValueKind.String)
            {
                var value = property.Value.GetString();
                if (value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl)) return value;
            }
            var nested = Correlation(property.Value); if (nested is not null) return nested;
        }
        return null;
    }
    public async Task DisconnectAsync()
    {
        string? session; ApiKey? key; int port;
        lock (_sync) { session = _session; key = SelectedKey(); port = _port; }
        Invalidate();
        if (_disposed || session is null || key is null) return;
        await _operation.WaitAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", key.Secret.Reveal());
            request.Headers.Add("Mcp-Session-Id", session); request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
            try { using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
            finally { request.Headers.Authorization = null; }
        }
        catch (Exception) { } // Session is already forgotten; idle expiry handles unavailable cleanup.
        finally { _operation.Release(); }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _settings.SettingsChanged -= SettingsChanged; _settings.KeyRevoked -= KeyRevoked;
        _lifetime.Cancel(); Invalidate(); _http.Dispose();
    }
    public override string ToString() => nameof(McpRunnerClient);
    private sealed class RunnerFailure(string message) : Exception(message);
}
