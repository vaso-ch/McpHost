using McpHost.Core.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.StdioShim;

/// <summary>A single-use transport bridge. It owns one HTTP client and one upstream session.</summary>
public sealed partial class StdioBridge : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly DiagnosticsHub _hub;
    private readonly Uri _endpoint;
    private readonly ApiKey _key;
    private readonly HttpClient _http;
    private readonly int _maximum;
    private readonly int _capacity;
    private readonly TimeSpan _deadline;
    private readonly SemaphoreSlim _writer = new(1);
    private readonly List<Task> _posts = [];
    private readonly TaskCompletionSource _fatal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _stop = new();
    private Stream _output = Stream.Null;
    private TextWriter _diagnostics = TextWriter.Null;
    private string? _session;
    private string? _protocol;
    private Task? _listen;
    private int _failure;
    private int _started;
    private volatile bool _tearingDown;

    public StdioBridge(SettingsService settings, string? keyId = null)
    {
        _hub = settings.Diagnostics;
        var snapshot = settings.Current;
        if (SettingsValidation.Validate(snapshot) != SettingsError.None) throw new InvalidOperationException("Invalid settings.");
        var host = snapshot.Configuration.Host;
        if (host.Bind != "127.0.0.1" || host.Path != "/mcp" || host.Port is < 1 or > 65535)
            throw new InvalidOperationException("Invalid loopback endpoint.");
        var now = DateTimeOffset.UtcNow;
        _key = (keyId is null
            ? snapshot.Keys.Where(k => k.Role == KeyRole.SharedApplication && !k.Revoked &&
                (k.ExpiresAt is null || k.ExpiresAt > now)).OrderBy(k => k.ExpiresAt is null ? 0 : 1).FirstOrDefault()
            : McpConnectionSnippet.ActiveHermesKeys(snapshot, now).FirstOrDefault(k => k.KeyId == keyId))
            ?? throw new InvalidOperationException("Active non-operator key required.");
        _endpoint = new Uri($"http://127.0.0.1:{host.Port}/mcp");
        _maximum = snapshot.Configuration.Runtime.MaxMessageBytes;
        _capacity = Math.Min(16, snapshot.Configuration.Runtime.QueueCapacity);
        _deadline = TimeSpan.FromSeconds(snapshot.Configuration.Runtime.DeadlineSeconds);
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = _capacity + 2,
            MaxResponseHeadersLength = 16
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public override string ToString() => nameof(StdioBridge);

    public async Task<int> RunAsync(Stream input, Stream output, TextWriter diagnostics, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Bridge already used.");
        _output = output;
        _diagnostics = TextWriter.Synchronized(diagnostics);
        _stop.Dispose();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reader = ReadInputAsync(input);
        try
        {
            await Task.WhenAny(reader, _fatal.Task).WaitAsync(token);
            if (reader.IsCompleted) await reader;
            _tearingDown = true;
            Task[] pending;
            lock (_posts) pending = _posts.ToArray();
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { Fail("Pending requests did not finish before EOF. Their outcomes may be unknown; no retry was attempted."); }
        }
        catch (OperationCanceledException) { Fail("Bridge cancelled."); }
        catch (Exception) { Fail("Transport failed. Request outcomes may be unknown; no retry was attempted."); }
        finally
        {
            _tearingDown = true;
            await _stop.CancelAsync();
            Task[] pending;
            lock (_posts) pending = _posts.ToArray();
            try { await Task.WhenAll(pending.Append(_listen ?? Task.CompletedTask).Append(reader)).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            await DeleteAsync();
        }
        return Volatile.Read(ref _failure) == 0 ? 0 : 1;
    }

    private async Task ReadInputAsync(Stream input)
    {
        var lines = new BoundedLineReader(input, _maximum);
        JsonElement? currentId = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                currentId = null;
                var line = await lines.ReadAsync(_stop.Token);
                _stop.Token.ThrowIfCancellationRequested();
                if (line is null) return;
                if (line.Length == 0) continue;
                currentId = null;
                using var document = Parse(line);
                var message = document.RootElement;
                string? method = message.TryGetProperty("method", out var name) ? name.GetString() : null;
                JsonElement? id = method is not null && message.TryGetProperty("id", out var value) ? value.Clone() : null;
                currentId = id;
                bool initialize = method == "initialize";
                if ((_session is null && !initialize) || (_session is not null && initialize))
                    throw new BridgeException("A fresh bridge requires exactly one initialize request.", -32600);
                if (initialize || id is null)
                {
                    // Handshake ordering and cancellation/response messages never wait behind tool calls.
                    await PostAsync(line, id, initialize);
                }
                else
                {
                    lock (_posts)
                    {
                        _posts.RemoveAll(task => task.IsCompleted);
                        if (_posts.Count >= _capacity) throw new BridgeException("Request capacity exceeded.");
                        _posts.Add(PostAsync(line, id, false));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            var safe = error as BridgeException ?? new BridgeException("Invalid JSON-RPC input.", -32700);
            await ErrorAsync(currentId, safe.Code, safe.Message);
            Fail(safe.Message);
        }
    }

    private HttpRequestMessage Request(HttpMethod method)
    {
        var request = new HttpRequestMessage(method, _endpoint);
        // Reveal only into request headers. No bearer in DefaultRequestHeaders, URI, diagnostics or stdin.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key.Secret.Reveal());
        request.Headers.Accept.ParseAdd(method == HttpMethod.Get ? "text/event-stream" : "application/json, text/event-stream");
        if (_session is not null) request.Headers.Add("Mcp-Session-Id", _session);
        if (_protocol is not null) request.Headers.Add("MCP-Protocol-Version", _protocol);
        return request;
    }

    private async Task PostAsync(byte[] bytes, JsonElement? id, bool initialize)
    {
        bool replied = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        deadline.CancelAfter(_deadline);
        using var request = Request(HttpMethod.Post);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new("application/json");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            CheckStatus(response);
            if (initialize && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            {
                var values = ids.ToArray();
                if (values.Length != 1 || values[0].Length is < 1 or > 256 || values[0].Any(c => c < 0x21 || c > 0x7e))
                    throw new BridgeException("Invalid upstream session header.");
                _session = values[0];
            }
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                if (id is not null) throw new BridgeException("Upstream did not answer the request.");
                return;
            }
            await ReadResponseAsync(response, false, async payload =>
            {
                using var document = Parse(payload);
                var root = document.RootElement;
                if (id is not null && root.TryGetProperty("id", out var responseId) &&
                    !root.TryGetProperty("method", out _) && JsonElement.DeepEquals(responseId, id.Value))
                {
                    if (replied) throw new BridgeException("Duplicate upstream response.");
                    if (initialize)
                    {
                        if (!root.TryGetProperty("result", out var result) || _session is null ||
                            !result.TryGetProperty("protocolVersion", out var version) || version.GetString() != "2025-11-25")
                        {
                            await EmitAsync(root);
                            replied = true;
                            throw new BridgeException("Upstream initialization failed or negotiated an unsupported profile.");
                        }
                        _protocol = version.GetString();
                    }
                    await EmitAsync(root);
                    replied = true;
                }
                else await EmitAsync(root);
            }, deadline.Token);
            if (id is not null && !replied) throw new BridgeException("Upstream disconnected before replying. Outcome may be unknown; no retry was attempted.");
            if (initialize && !_singleClient) _listen = ListenAsync();
        }
        catch (Exception error)
        {
            string message = error is BridgeException known ? known.Message :
                "Upstream unavailable, disconnected, or timed out. Outcome may be unknown; no retry was attempted.";
            if (id is not null && !replied) await ErrorAsync(id, -32000, message);
            Fail(message);
        }
        finally { request.Headers.Authorization = null; }
    }

    private async Task ListenAsync()
    {
        using var request = Request(HttpMethod.Get);
        try
        {
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            headers.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed) return;
            CheckStatus(response);
            await ReadResponseAsync(response, true, async bytes =>
            {
                using var document = Parse(bytes);
                await EmitAsync(document.RootElement);
            }, _stop.Token);
            if (!_tearingDown) Fail("Upstream event stream disconnected. Start a new bridge and initialize; no reconnect was attempted.");
        }
        catch (Exception) when (_tearingDown || _stop.IsCancellationRequested) { }
        catch (Exception error) { Fail(error is BridgeException known ? known.Message : "Upstream event stream failed. No reconnect was attempted."); }
        finally { request.Headers.Authorization = null; }
    }

    private async Task ReadResponseAsync(HttpResponseMessage response, bool listening, Func<byte[], Task> emit, CancellationToken token)
    {
        if (!listening && response.Content.Headers.ContentLength > _maximum) throw new BridgeException("Upstream message size limit exceeded.");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type == "application/json" && !listening)
        {
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, _maximum + 1 - (int)body.Length)), token);
                if (n == 0) break;
                body.Write(buffer, 0, n);
                if (body.Length > _maximum) throw new BridgeException("Upstream message size limit exceeded.");
            }
            await emit(body.ToArray());
            return;
        }
        if (type != "text/event-stream") throw new BridgeException("Unsupported upstream response format.");
        var lines = new BoundedLineReader(stream, _maximum);
        using var data = new MemoryStream();
        int eventBytes = 0;
        long total = 0;
        while (true)
        {
            var line = await lines.ReadAsync(token);
            if (line is null) break;
            total += line.Length + 1;
            eventBytes += line.Length + 1;
            if ((!listening && total > _maximum) || eventBytes > _maximum)
                throw new BridgeException("Upstream message size limit exceeded.");
            if (line.Length == 0)
            {
                if (data.Length > 0) await emit(data.ToArray());
                data.SetLength(0);
                eventBytes = 0;
            }
            else if (line.AsSpan().StartsWith("data:"u8))
            {
                int start = line.Length > 5 && line[5] == 32 ? 6 : 5;
                if (data.Length > 0) data.WriteByte(10);
                data.Write(line, start, line.Length - start);
            }
            else if (line.AsSpan().SequenceEqual("data"u8)) { /* Empty SSE priming field. */ }
        }
        if (data.Length != 0) throw new BridgeException("Incomplete upstream event.");
    }

    private static JsonDocument Parse(byte[] bytes)
    {
        try
        {
            _ = Utf8.GetCharCount(bytes);
            var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            bool valid = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("jsonrpc", out var version) &&
                version.ValueKind == JsonValueKind.String && version.GetString() == "2.0";
            if (valid)
            {
                bool method = root.TryGetProperty("method", out var name);
                bool id = root.TryGetProperty("id", out var value);
                valid = (!id || value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null) &&
                    (method ? name.ValueKind == JsonValueKind.String : id && (root.TryGetProperty("result", out _) ^ root.TryGetProperty("error", out _)));
            }
            if (valid) return document;
            document.Dispose();
            throw new BridgeException("Invalid JSON-RPC message.", -32600);
        }
        catch (JsonException) { throw new BridgeException("Malformed JSON-RPC message.", -32700); }
        catch (DecoderFallbackException) { throw new BridgeException("Invalid UTF-8 message.", -32700); }
    }

    private async Task EmitAsync(JsonElement message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > _maximum) throw new BridgeException("Output message size limit exceeded.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _writer.WaitAsync(deadline.Token);
        try
        {
            await _output.WriteAsync(bytes, deadline.Token);
            await _output.WriteAsync("\n"u8.ToArray(), deadline.Token);
            await _output.FlushAsync(deadline.Token);
        }
        finally { _writer.Release(); }
    }

    private async Task ErrorAsync(JsonElement? id, int code, string message)
    {
        try { await EmitAsync(JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id, error = new { code, message } })); }
        catch (Exception) { Fail("Could not write MCP output."); }
    }

    private void Fail(string message)
    {
        if (Interlocked.Exchange(ref _failure, 1) == 0)
            try { _hub.Stderr(_diagnostics, "McpHost.StdioShim: " + message); } catch (IOException) { }
        _fatal.TrySetResult();
        _stop.Cancel();
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new BridgeException((int)response.StatusCode switch
            {
                401 => "Upstream authentication failed.", 403 => "Upstream access denied.",
                413 => "Upstream message size limit exceeded.", 429 => "Upstream capacity exceeded; no retry was attempted.",
                >= 300 and < 400 => "Upstream redirect refused. Credentials were not forwarded.",
                404 => "Upstream session or endpoint is unavailable. A fresh initialize is required.",
                _ => "Upstream HTTP request failed. Outcome may be unknown; no retry was attempted."
            });
    }

    private async Task DeleteAsync(CancellationToken token = default)
    {
        if (_session is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = Request(HttpMethod.Delete);
        try { using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
        catch (Exception) { /* Best-effort teardown; never retry. */ }
        finally { request.Headers.Authorization = null; _session = null; }
    }

    public void Dispose() { _http.Dispose(); _stop.Dispose(); _writer.Dispose(); }
}
