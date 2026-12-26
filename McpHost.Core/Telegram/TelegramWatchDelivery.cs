using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed record TelegramWatchEvent(int Version, string Kind, Guid EventId, Guid WatchId, string AgentId,
    string PeerType, long PeerId, int MessageId, DateTimeOffset MessageDate)
{
    // The legacy adapter's version 1 JSON and durable inbox must remain metadata-only.
    [JsonIgnore] internal IReadOnlyList<GrokWatchMessage>? Messages { get; init; }
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
}

public sealed record TelegramWatchAck(Guid EventId, bool Accepted);

internal sealed record WatchDeliveryResult(string? Error = null, bool Blocked = false, TimeSpan? RetryAfter = null);

internal interface IWatchDelivery
{
    Task<WatchDeliveryResult> SendAsync(TelegramWatchReceiver receiver, SecretValue secret, TelegramWatchEvent data,
        CancellationToken token);
}

internal sealed class GrokWebhookWatchDelivery(GrokRoutineWebhookAdapter adapter) : IWatchDelivery
{
    public async Task<WatchDeliveryResult> SendAsync(TelegramWatchReceiver receiver, SecretValue secret,
        TelegramWatchEvent data, CancellationToken token)
    {
        if (!receiver.IsGrok || receiver.AgentId != data.AgentId || data.Messages is not { Count: > 0 } messages)
            return new("INVALID_RECEIVER", true);
        var json = JsonSerializer.Serialize(new
        {
            data.Version, data.Kind, data.EventId, data.WatchId, data.AgentId, data.PeerType, data.PeerId,
            message_ids = messages.Select(m => m.MessageId), messages
        }, TelegramWatchEvent.Json);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var (status, retryAfter) = await adapter.PostAsync(receiver.AgentId, json, data.EventId, timeout.Token)
                .ConfigureAwait(false);
            return status switch
            {
                >= 200 and <= 299 => new(),
                429 or >= 500 => new($"HTTP_{status}", RetryAfter: retryAfter),
                >= 300 => new($"HTTP_{status}", true),
                -1 => new("CERTIFICATE", true),
                _ => new("CONNECTION")
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("TIMEOUT"); }
    }
}

internal sealed class TelegramWatchDelivery : IWatchDelivery
{
    public async Task<WatchDeliveryResult> SendAsync(TelegramWatchReceiver receiver, SecretValue secret,
        TelegramWatchEvent data, CancellationToken token)
    {
        bool certificateRejected = false;
        using var handler = new HttpClientHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                certificateRejected = certificate is null || DateTime.UtcNow < certificate.NotBefore.ToUniversalTime() ||
                    DateTime.UtcNow > certificate.NotAfter.ToUniversalTime() ||
                    !string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256),
                        receiver.CertificateSha256, StringComparison.OrdinalIgnoreCase);
                return !certificateRejected;
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4096 };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://127.0.0.1:{receiver.Port}/v1/telegram/events");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.Reveal());
        request.Headers.Add("Idempotency-Key", data.EventId.ToString("D"));
        request.Content = JsonContent.Create(data, options: TelegramWatchEvent.Json);
        try
        {
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 500 and not 429) return new($"HTTP_{status}", Blocked: true);
            if (status == 429 || status >= 500)
            {
                var retry = response.Headers.RetryAfter;
                return new($"HTTP_{status}", RetryAfter: retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow));
            }
            if (status != 200) return new("INVALID_ACK");
            var ack = await response.Content.ReadFromJsonAsync<TelegramWatchAck>(TelegramWatchEvent.Json, token)
                .ConfigureAwait(false);
            return ack is { Accepted: true } && ack.EventId == data.EventId ? new() : new("INVALID_ACK");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("TIMEOUT"); }
        catch (HttpRequestException) { return certificateRejected ? new("CERTIFICATE", true) : new("CONNECTION"); }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        { return new("INVALID_ACK"); }
    }
}
