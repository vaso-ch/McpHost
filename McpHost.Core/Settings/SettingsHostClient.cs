using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text.Json;
using McpHost.Core.Diagnostics;
namespace McpHost.Core.Settings;

public sealed record SessionListResult(bool Available, ImmutableArray<SessionSummary> Sessions);
public sealed record SettingsReloadResult(bool Success, bool RestartRequired, bool NotificationFailed = false);
public sealed record TelegramResumeResult(bool Connected);
public sealed record TelegramSuspendResult(bool Suspended);

// Only the local operator role is used here; never exposed as an MCP client key.
public sealed class SettingsHostClient : IDisposable
{
    private readonly HttpClient _client;
    private readonly ApiKey? _operator;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public SettingsHostClient(SettingsService settings, int? port = null)
    {
        var current = settings.Current;
        if (SettingsValidation.Validate(current) != SettingsError.None) throw new InvalidOperationException("Invalid settings.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var now = DateTimeOffset.UtcNow;
        _operator = current.Keys.FirstOrDefault(key => key.Role == KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > now));
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port ?? current.Configuration.Host.Port}"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }
    public async Task<SessionListResult> ListAsync(CancellationToken token = default)
    {
        var data = await SendAsync(HttpMethod.Get, "/admin/sessions", token);
        if (data is null) return new(false, []);
        try
        {
            var sessions = JsonSerializer.Deserialize<ImmutableArray<SessionSummary>>(data, Json);
            return sessions.IsDefault ? new(false, []) : new(true, sessions);
        }
        catch (JsonException) { return new(false, []); }
    }
    public async Task<SettingsReloadResult> ReloadAsync(CancellationToken token = default)
    {
        var data = await SendAsync(HttpMethod.Post, "/admin/settings/reload", token);
        if (data is null) return new(false, false);
        try { return JsonSerializer.Deserialize<SettingsReloadResult>(data, Json) ?? new(false, false); }
        catch (JsonException) { return new(false, false); }
    }
    public async Task<TelegramResumeResult> ResumeTelegramAsync(CancellationToken token = default)
    {
        var data = await SendAsync(HttpMethod.Post, "/admin/telegram/resume", token, TimeSpan.FromSeconds(45));
        if (data is null) return new(false);
        try { return JsonSerializer.Deserialize<TelegramResumeResult>(data, Json) ?? new(false); }
        catch (JsonException) { return new(false); }
    }
    public async Task<TelegramSuspendResult> SuspendTelegramAsync(CancellationToken token = default)
    {
        var data = await SendAsync(HttpMethod.Post, "/admin/telegram/suspend", token, TimeSpan.FromSeconds(15));
        if (data is null) return new(false);
        try { return JsonSerializer.Deserialize<TelegramSuspendResult>(data, Json) ?? new(false); }
        catch (JsonException) { return new(false); }
    }
    public async Task<McpTrafficPage> ListTrafficAsync(int offset = 0, int pageSize = 50, CancellationToken token = default)
    {
        var data = await SendAsync(HttpMethod.Get, $"/admin/traffic?offset={offset}&pageSize={pageSize}", token);
        if (data is null) return new(false, [], 0);
        try { return JsonSerializer.Deserialize<McpTrafficPage>(data, Json) ?? new(false, [], 0); }
        catch (JsonException) { return new(false, [], 0); }
    }
    public async Task<McpTrafficDetail?> GetTrafficAsync(string id, CancellationToken token = default)
    {
        if (id.Length != 45 || id[12] != '-' || !id[..12].All(char.IsAsciiDigit) || !Guid.TryParseExact(id[13..], "N", out _)) return null;
        var data = await SendAsync(HttpMethod.Get, "/admin/traffic/" + id, token, TimeSpan.FromSeconds(10), 32 * 1024 * 1024);
        if (data is null) return null;
        try { return JsonSerializer.Deserialize<McpTrafficDetail>(data, Json); }
        catch (JsonException) { return null; }
    }
    private async Task<byte[]?> SendAsync(HttpMethod method, string path, CancellationToken token, TimeSpan? timeout = null, int maxBytes = 262144)
    {
        if (_operator is null) return null;
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _operator.Secret.Reveal());
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(2));
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                int count = await stream.ReadAsync(buffer, deadline.Token);
                if (count == 0) return output.ToArray();
                if (output.Length + count > maxBytes) return null;
                output.Write(buffer, 0, count);
            }
        }
        catch (Exception) { return null; }
        finally { request.Headers.Authorization = null; }
    }
    public override string ToString() => nameof(SettingsHostClient);
    public void Dispose() => _client.Dispose();
}
