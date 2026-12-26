using System.Text;
using System.Text.Json;

namespace McpHost.StdioShim;

public sealed partial class StdioBridge
{
    private bool _singleClient;
    // The CLI uses the same transport, authentication, protocol checks and SSE reader as the shim.
    public async Task<JsonElement> CallAsync(string tool, JsonElement args, TimeSpan wait, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException();
        _singleClient = true;
        _stop.Dispose();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var output = new MemoryStream();
        _output = output;
        async Task<JsonElement> Send(object body, int? id, bool initialize = false)
        {
            output.SetLength(0);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
            if (bytes.Length > _maximum) throw new ArgumentException();
            await PostAsync(bytes, id == null ? null : JsonSerializer.SerializeToElement(id), initialize);
            token.ThrowIfCancellationRequested();
            if (_failure != 0) throw new IOException();
            if (id == null) return default;
            foreach (var line in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var value = JsonSerializer.Deserialize<JsonElement>(line);
                if (value.TryGetProperty("id", out var received) && received.TryGetInt32(out var n) && n == id)
                {
                    if (!value.TryGetProperty("result", out var result)) throw new InvalidOperationException();
                    return result;
                }
            }
            throw new IOException();
        }
        try
        {
            await Send(new
            {
                jsonrpc = "2.0",
                method = "initialize",
                id = 1,
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "McpHost.Notify", version = "1.0" }
                }
            }, 1, true);
            await Send(new { jsonrpc = "2.0", method = "notifications/initialized" }, null);
            int id = 2;
            long end = Environment.TickCount64 + (long)wait.TotalMilliseconds;
            while (true)
            {
                var result = await Send(new { jsonrpc = "2.0", method = "tools/call", id, @params = new { name = tool, arguments = args } }, id);
                var data = result.GetProperty("structuredContent");
                if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
                {
                    if (data.TryGetProperty("error", out var detail) && detail.TryGetProperty("code", out var code) &&
                        code.GetString() is "MODULE_UNAVAILABLE" or "UPSTREAM_UNAVAILABLE" or "TIMEOUT" or "RATE_LIMITED")
                        throw new IOException();
                    throw new InvalidOperationException();
                }
                var left = end - Environment.TickCount64;
                if (tool != "telegram_bot_get_decision" || data.GetProperty("state").GetString() != "open" || left <= 0) return data;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(left, 300000)), token);
                id++;
            }
        }
        finally { await DeleteAsync(token).ConfigureAwait(false); }
    }
}
