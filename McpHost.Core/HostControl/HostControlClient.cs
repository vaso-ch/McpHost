using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.HostControl;

public sealed record HostInformation(string State, int Pid, double UptimeSeconds);
public sealed record HostPort(int Configured, bool Listening, string State);
public sealed record HostModule(bool Enabled, string Lifecycle, string Connection, string? Activity = null);
public sealed record HostStatus(HostInformation Host, bool Liveness, bool Readiness, HostPort Port,
    ImmutableDictionary<string, HostModule> Modules)
{
    public Diagnostics.CommandSnapshot? History { get; init; }
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static HostStatus? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var status = JsonSerializer.Deserialize<HostStatus>(json, Json);
            if (status?.Host is null || status.Port is null || status.Modules is null ||
                status.Host.Pid <= 0 || status.Host.UptimeSeconds < 0 || !double.IsFinite(status.Host.UptimeSeconds) ||
                status.Port.Configured is < 1 or > 65535 ||
                (status.Readiness && (!status.Liveness || !status.Port.Listening || status.Host.State != "ready")) ||
                status.Host.State is not ("starting" or "ready" or "stopping" or "stopped" or "faulted")) return null;
            // Only fixed vocabulary reaches UI, even if the configured port belongs to another server.
            var modules = ImmutableDictionary.CreateBuilder<string, HostModule>();
            foreach (var name in new[] { "demo", "telegram_user", "telegram_bot", "bridge" })
            {
                if (!status.Modules.TryGetValue(name, out var module) || module is null) return null;
                modules[name] = module with { Activity=null, Lifecycle = SafeState(module.Lifecycle), Connection = SafeState(module.Connection) };
            }
            if (status.Modules.TryGetValue("video", out var video) && video is { Enabled: true })
                modules["video"] = new(true, SafeState(video.Lifecycle), SafeState(video.Connection),
                    video.Activity is { Length: <= 120 } activity && System.Text.RegularExpressions.Regex.IsMatch(activity, @"^[a-z0-9 ,/%_-]+$") ? activity : "");
            foreach (var name in new[]{"element_user","word","excel","outlook"})
                if (status.Modules.TryGetValue(name,out var extra) && extra is { Enabled:true })
                    modules[name]=new(true,SafeState(extra.Lifecycle),SafeState(extra.Connection));
            if (status.History is { } h && (h.Points is not { Length: <=1080 } || h.Recent is not { Length: <=12 } ||
                h.Points.Concat(h.Recent).Any(x => x == null || x.Module == null || x.Module is not ("demo" or "telegram_user" or "telegram_bot" or "video" or "bridge" or "element_user" or "word" or "excel" or "outlook") ||
                    x.Tool is not { Length: >0 and <=128 } || !System.Text.RegularExpressions.Regex.IsMatch(x.Tool, @"\A[a-z0-9_-]+\z") ||
                    x.Cpu<0 || x.Calls <= 0 || x.Milliseconds < 0 || x.Minute < 0 || x.Minute > 253402300799L/60)))
                status = status with { History = null };
            return status with { Modules = modules.ToImmutable(), Port = status.Port with { State = SafeState(status.Port.State) } };
        }
        catch (JsonException) { return null; }
    }
    private static string SafeState(string value) => value is "disabled" or "not_installed" or "initializing" or
        "starting" or "ready" or "stopping" or "stopped" or "faulted" or "degraded" or "connecting" or
        "needs_auth" or "needs_secret" or "not_connected" or "connected" or "polling" or "listening" or "not_listening"
        ? value : "unknown";
}

public enum ControlFailure { None, Unreachable, Timeout, Unauthorized, MissingKey, InvalidResponse }
public sealed record StatusResult(HostStatus? Status, ControlFailure Failure);
public interface IHostControlClient : IDisposable
{
    Task<StatusResult> GetStatusAsync(CancellationToken token);
    Task<ControlFailure> StopAsync(CancellationToken token);
}

public sealed class HostControlClient : IHostControlClient
{
    private readonly HttpClient _http;
    private readonly SettingsService _settings;
    public HostControlClient(SettingsService settings, int port, HttpMessageHandler? handler = null)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _settings = settings;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(4) };
    }
    public async Task<StatusResult> GetStatusAsync(CancellationToken token = default)
    {
        var (failure, data) = await SendAsync(false, token);
        if (failure != ControlFailure.None) return new(null, failure);
        var status = HostStatus.Parse(data!);
        return status is null || status.Port.Configured != _http.BaseAddress!.Port ? new(null, ControlFailure.InvalidResponse) : new(status, ControlFailure.None);
    }
    public async Task<ControlFailure> StopAsync(CancellationToken token = default) => (await SendAsync(true, token)).Failure;
    private async Task<(ControlFailure Failure, byte[]? Data)> SendAsync(bool stop, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var key = _settings.Current.Keys.Where(k => !k.Revoked && (k.ExpiresAt is null || k.ExpiresAt > now))
            .OrderByDescending(k => k.Role == KeyRole.Operator).FirstOrDefault(k => !stop || k.Role == KeyRole.Operator);
        if (key is null) return (ControlFailure.MissingKey, null);
        using var request = new HttpRequestMessage(stop ? HttpMethod.Post : HttpMethod.Get, stop ? "/admin/stop" : "/status");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Secret.Reveal());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (ControlFailure.Unauthorized, null);
            if (response.StatusCode != (stop ? HttpStatusCode.Accepted : HttpStatusCode.OK)) return (ControlFailure.InvalidResponse, null);
            if (stop) return (ControlFailure.None, null);
            if (response.Content.Headers.ContentLength > 262144) return (ControlFailure.InvalidResponse, null);
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                int count = await input.ReadAsync(buffer, deadline.Token);
                if (count == 0) return (ControlFailure.None, output.ToArray());
                if (output.Length + count > 262144) return (ControlFailure.InvalidResponse, null);
                output.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (ControlFailure.Timeout, null); }
        catch (HttpRequestException ex) { return (ex.HttpRequestError == HttpRequestError.ConnectionError ? ControlFailure.Unreachable : ControlFailure.InvalidResponse, null); }
        catch (IOException) { return (ControlFailure.InvalidResponse, null); }
        finally { request.Headers.Authorization = null; }
    }
    public void Dispose() => _http.Dispose();
    public override string ToString() => nameof(HostControlClient);
}
