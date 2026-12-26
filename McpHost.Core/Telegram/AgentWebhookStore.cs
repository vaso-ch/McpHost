using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpHost.Core.Diagnostics;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed class AgentWebhookStore(string settingsDirectory, ISecretProtector? protector = null)
{
    private readonly ISecretProtector _protector = protector ?? new CurrentUserDpapiProtector();
    internal sealed record Endpoint(string Address, string Header, string Key)
    {
        public override string ToString() => "[protected receiver]";
    }
    private string FileFor(string id)
    {
        var folder = Path.Combine(settingsDirectory, "Telegram", "Routines");
        StorePermissions.PrepareDirectory(folder);
        var path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant()))) + ".dpapi");
        StorePermissions.RejectLink(path);
        return path;
    }
    public bool Configured(string id) => File.Exists(FileFor(id));
    internal string Revision(string id) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FileFor(id))));
    public void Clear(string id) => File.Delete(FileFor(id));
    public void Save(string id, string address, string header, string key) =>
        SaveEndpoint(id, Validate(address, header, key));

    // The Grok dialog accepts either the Key field or the entire copied Authorization line.
    // A custom header keeps its exact value. Previously saved credentials are never rewritten on read.
    public void SaveRoutine(string id, string address, string key, string? customHeader = null) =>
        SaveEndpoint(id, Routine(address, key, customHeader));

    internal static Endpoint Routine(string address, string key, string? customHeader)
    {
        if (customHeader != null) return Validate(address.Trim(), customHeader.Trim(), key);
        var value = key.Trim();
        const string prefix = "Authorization:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) value = value[prefix.Length..].TrimStart();
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value[7..].TrimStart();
        if (value.Length == 0 || value.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            value.Any(c => char.IsWhiteSpace(c) || c == ':')) throw new ArgumentException("Invalid authorization.");
        return Validate(address.Trim(), "Authorization", "Bearer " + value);
    }

    private static Endpoint Validate(string address, string header, string key)
    {
        if (address.Length > 4096 || address.Any(char.IsControl) || !Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
            header.Length is < 1 or > 64 || !header.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            header.ToLowerInvariant() is "host" or "connection" or "content-length" or "transfer-encoding" or "cookie" or "proxy-authorization" ||
            string.IsNullOrWhiteSpace(key) || key.Length > 4096 || key.Any(c => c < ' ' || c > '~'))
            throw new ArgumentException("Invalid routine settings.");
        return new(address, header, key);
    }

    private void SaveEndpoint(string id, Endpoint endpoint)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Invalid recipient.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(endpoint);
        try { TelegramWatchStore.Replace(FileFor(id), _protector.Protect(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal Endpoint? Load(string id)
    {
        var path = FileFor(id);
        if (!File.Exists(path)) return null;
        StorePermissions.ProtectFile(path);
        var bytes = _protector.Unprotect(File.ReadAllBytes(path));
        try { return JsonSerializer.Deserialize<Endpoint>(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Register(string id, SecretSanitizer sanitizer)
    {
        if (Load(id) is not { } endpoint) return;
        sanitizer.Register([SecretValue.FromValue(endpoint.Address), SecretValue.FromValue(endpoint.Key)]);
    }
}

public sealed record RoutineCheck(int Status, string Code)
{
    public bool Accepted => Status is >= 200 and <= 299;
}

public interface IAgentTriggerAdapter
{
    Task<int> PostAsync(string agentId, string json, CancellationToken token);
}

public sealed class GrokRoutineWebhookAdapter : IAgentTriggerAdapter, IDisposable
{
    private readonly AgentWebhookStore _store;
    private readonly HttpClient _http;
    public GrokRoutineWebhookAdapter(AgentWebhookStore store, HttpMessageHandler? handler = null)
    {
        _store = store;
        _http = new(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null
        })
        { Timeout = TimeSpan.FromSeconds(15) };
    }
    public async Task<int> PingAsync(string agentId, CancellationToken token = default) =>
        (await CheckAsync(agentId, token).ConfigureAwait(false)).Status;

    public Task<RoutineCheck> CheckAsync(string agentId, CancellationToken token = default) =>
        ProbeAsync(() => _store.Load(agentId), token);

    public Task<RoutineCheck> CheckDraftAsync(string address, string key, string? customHeader = null,
        CancellationToken token = default) =>
        ProbeAsync(() => AgentWebhookStore.Routine(address, key, customHeader), token);

    private async Task<RoutineCheck> ProbeAsync(Func<AgentWebhookStore.Endpoint?> load, CancellationToken token)
    {
        try
        {
            if (load() is not { } target) return new(0, "missing");
            var response = await SendAsync(target, """{"kind":"ping"}""", null, token).ConfigureAwait(false);
            return new(response.Status, response.Status == 0 ? "invalid" : "http");
        }
        catch (OperationCanceledException) { return new(0, token.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (HttpRequestException error)
        {
            return new(0, error.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns",
                HttpRequestError.SecureConnectionError => "tls",
                _ => "network"
            });
        }
        catch (ArgumentException) { return new(0, "invalid"); }
        catch (Exception) { return new(0, "storage"); }
    }

    public async Task<int> PostAsync(string agentId, string json, CancellationToken token) =>
        (await PostAsync(agentId, json, null, token).ConfigureAwait(false)).Status;

    internal async Task<(int Status, TimeSpan? RetryAfter)> PostAsync(string agentId, string json,
        Guid? eventId, CancellationToken token)
    {
        try
        {
            if (_store.Load(agentId) is not { } target) return (0, null);
            return await SendAsync(target, json, eventId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (eventId.HasValue) { throw; }
        catch (HttpRequestException ex) when (eventId.HasValue && ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        { return (-1, null); }
        catch (Exception) { return (0, null); }
    }
    private async Task<(int Status, TimeSpan? RetryAfter)> SendAsync(AgentWebhookStore.Endpoint target,
        string json, Guid? eventId, CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, target.Address);
        if (req.RequestUri?.Scheme != Uri.UriSchemeHttps ||
            !req.Headers.TryAddWithoutValidation(target.Header, target.Key)) return (0, null);
        if (eventId is Guid id && !req.Headers.Contains("Idempotency-Key"))
            req.Headers.Add("Idempotency-Key", id.ToString("D"));
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var retry = response.Headers.RetryAfter;
        return ((int)response.StatusCode, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class BotWebhookQueue(TelegramBotStore store, Func<TelegramBotSettings> config,
    AgentWebhookStore endpoints, IAgentTriggerAdapter transport)
{
    internal void Enqueue(TelegramBotAgent target, string text, long? reply = null, BotDecision? answer = null)
    {
        var n = answer == null ? null : store.Find(answer.NotificationId);
        var sender = config().WebhookSenderName?.Trim();
        var body = new JsonObject
        {
            ["source"] = "mcphost-telegram",
            ["event_id"] = Guid.NewGuid().ToString("D"),
            ["kind"] = answer == null ? "message" : "decision_answer",
            ["target"] = new JsonObject { ["id"] = target.Id, ["name"] = target.Name },
            ["relay"] = false,
            ["from"] = $"{(string.IsNullOrEmpty(sender) ? "User" : sender)} (Telegram)",
            ["text"] = text,
            ["reply_to_notification_id"] = reply,
            ["sent_at"] = store.Now,
            ["reply_hint"] = "Ответить через telegram_bot_agent_reply или McpHost.Notify reply --as <агент> --stdin"
        };
        if (answer != null)
        {
            body["decision_id"] = answer.Id;
            body["project"] = n?.Project;
            body["thread_id"] = n?.ThreadId;
            body["question"] = answer.Question;
            body["chosen_text"] = answer.ChosenText;
            body["free_text"] = answer.FreeText;
        }
        store.Enqueue("agent_webhook", target.Id, body.ToJsonString(), decision: answer?.Id);
    }

    internal async Task<bool> RunOnceAsync(Action<string> report, CancellationToken token)
    {
        var job = store.Take("agent_webhook");
        if (job == null) return false;
        var c = config();
        var target = c.Agent(job.Target);
        int status = 0;
        try
        {
            if (target != null)
            {
                bool relay = !endpoints.Configured(target.Id);
                var dest = relay ? c.Agent(c.RelayAgentId) : target;
                if (dest != null && endpoints.Configured(dest.Id))
                {
                    var body = JsonNode.Parse(job.Payload)!.AsObject();
                    body["relay"] = relay;
                    status = await transport.PostAsync(dest.Id, body.ToJsonString(), token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) { status = 0; }
        if (token.IsCancellationRequested)
        {
            store.Exec("UPDATE outbox SET state='pending',attempts=attempts-1 WHERE bot=$b AND id=$0", job.Id);
            return false;
        }
        store.Atomic(() =>
        {
            var result = store.Complete(job, status is >= 200 and < 300 ? null : status == 0 ? "UNAVAILABLE" : "HTTP_" + status,
                target != null && (status is 0 or 429 or >= 500));
            if (result == "failed") report("Не удалось доставить сообщение агенту " + (target?.Name ?? "из реестра") + ". Проверьте настройки получателя.");
            return true;
        });
        return true;
    }
}
