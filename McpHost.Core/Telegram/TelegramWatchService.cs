using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed partial class TelegramWatchService : IAsyncDisposable
{
    private readonly SettingsService _settings;
    private readonly TelegramSessionManager _session;
    private readonly TelegramWatchStore _store;
    private readonly TimeProvider _clock;
    private readonly IWatchDelivery _delivery;
    private readonly AgentWebhookStore _endpoints;
    private readonly GrokRoutineWebhookAdapter _adapter;
    private readonly GrokWebhookWatchDelivery _grok;
    internal TelegramWatchCircles Circles => _settings.Current.Configuration.TelegramWatchCircles;
    private readonly ISecretProtector _protector;
    private readonly SemaphoreSlim _creation = new(1);
    private readonly Dictionary<Guid, Page> _pages = [];
    private sealed record Page(long Account, string Client, string? Key, string Agent, int Index, DateTimeOffset Until);
    private DateTimeOffset Now => _clock.GetUtcNow();
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static ModuleResult Ok(object data) => ModuleResult.Success(JsonSerializer.SerializeToElement(data, Json));
    private static ModuleResult Denied() => ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
    private static ModuleResult Unavailable() => ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE);

    public TelegramWatchService(SettingsService settings, TelegramSessionManager session)
        : this(settings, session, TimeProvider.System, new TelegramWatchDelivery(), new CurrentUserDpapiProtector()) { }

    internal TelegramWatchService(SettingsService settings, TelegramSessionManager session, TimeProvider clock,
        IWatchDelivery delivery, ISecretProtector protector, HttpMessageHandler? grokHandler = null)
    {
        _settings = settings;
        _session = session;
        _clock = clock;
        _delivery = delivery;
        _protector = protector;
        _store = new(settings.StorageDirectory ?? throw new IOException());
        _endpoints = new(settings.StorageDirectory, protector);
        _adapter = new(_endpoints, grokHandler);
        _grok = new(_adapter);
        settings.SettingsChanged += PolicyChanged;
    }

    private static bool CanRead(AppSettings app, string client, string? keyId, DateTimeOffset now) =>
        app.Keys.Any(k => k.Role == KeyRole.Client && k.ClientId == client && k.KeyId == keyId && !k.Revoked &&
            (k.ExpiresAt is null || k.ExpiresAt > now) &&
            k.Scopes.Any(s => s.ModuleId == "telegram_user" && s.Operation == Operation.Read));

    private static TelegramWatchReceiver? Receiver(AppSettings app, string client, string? keyId) =>
        app.Configuration.WatchReceiver(client, keyId);

    private bool Authorized(ModuleExecutionContext context, TelegramPeer? peer)
    {
        var app = _settings.Current;
        return app.Configuration.Modules.TelegramUser && context.Role == CallerRole.Client &&
            CanRead(app, context.ClientId, context.KeyId, Now) &&
            (peer is null || TelegramReadAllowlist.Allows(app.Configuration.TelegramReadAllowlist, peer));
    }

    private void PolicyChanged()
    {
        _content.Clear();
        if (_store.Exists) Transaction(_ => true);
    }

    private string ReceiverRevision(TelegramWatchReceiver target) =>
        target.IsGrok ? _endpoints.Revision(target.AgentId) : target.Revision;

    private T Transaction<T>(Func<List<ChatWatch>, T> action) => _store.Update(rows =>
    {
        var app = _settings.Current;
        var account = _session.ConnectedAccountId;
        var now = Now;
        var registered = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Configured(string agent) => registered.TryGetValue(agent, out var ready)
            ? ready : registered[agent] = _endpoints.Configured(agent);
        foreach (var w in rows.Where(w => w.Live))
        {
            var target = Receiver(app, w.ClientId, w.KeyId);
            if (w.Current.ExpiresAt <= now) w.Stop("expired");
            else if (account.HasValue && account != w.AccountId || target is null || target.AgentId != w.AgentId ||
                target.IsGrok != w.Grok || w.Grok && !Configured(w.AgentId) ||
                !CanRead(app, w.ClientId, w.KeyId, now) ||
                !TelegramReadAllowlist.Allows(app.Configuration.TelegramReadAllowlist, w.Peer))
                w.Stop("stopped");
            else
            {
                if (w.BlockedRevision is not null && ReceiverRevision(target) != w.BlockedRevision)
                    w.BlockedRevision = w.DeliveryError = null;
                w.State = !app.Configuration.Modules.TelegramUser || account is null || w.ReadError is not null ||
                    w.BlockedRevision is not null ? "paused" : "active";
            }
        }
        var result = action(rows);
        if (!_content.IsEmpty)
        {
            var pending = rows.Where(w => w.Live && w.Grok).SelectMany(w => w.Queue.Select(e => e.EventId)).ToHashSet();
            foreach (var (id, cached) in _content)
                if (!pending.Contains(id) || cached.Until <= now) _content.TryRemove(id, out _);
        }
        return result;
    });

    internal async Task<ModuleResult> ExecuteAsync(WatchCommand command, ModuleExecutionContext context)
    {
        var token = context.CancellationToken;
        if (!Authorized(context, command.Peer)) return Denied();
        var target = Receiver(_settings.Current, context.ClientId, context.KeyId);
        if (target is null) return Unavailable();
        try
        {
            if (command.Peer is not null || _session.WatchOwnerAccountId is null)
                await _session.RetryForRequestAsync(token).ConfigureAwait(false);
            long? Account() => command.Peer is null ? _session.WatchOwnerAccountId : _session.ConnectedAccountId;
            if (Account() is not long account)
                return _session.Status.State == "needs_auth" ? ModuleResult.Failure(ToolErrorCode.AUTH_REQUIRED) :
                    ModuleResult.Failure(ToolErrorCode.UPSTREAM_UNAVAILABLE, true);
            bool Own(ChatWatch w) => w.AccountId == account && w.ClientId == context.ClientId &&
                w.KeyId == context.KeyId && w.AgentId == target.AgentId;
            bool Allowed() => Authorized(context, command.Peer) && Account() == account &&
                Receiver(_settings.Current, context.ClientId, context.KeyId) == target;
            if (command.Peer is null)
                return Transaction(rows =>
                {
                    if (!Allowed()) return Denied();
                    var owned = rows.Where(Own);
                    if (command.WatchId is not Guid id) return List(owned, command, context, account, target.AgentId);
                    var watch = owned.FirstOrDefault(w => w.WatchId == id);
                    if (watch is null) return ModuleResult.Failure(ToolErrorCode.NOT_FOUND);
                    var status = watch.Live ? "stopped" : "already_stopped";
                    if (watch.Live) watch.Stop("stopped");
                    return Ok(new { watch_id = id, status });
                });

            if (command.IncludeText == true && !target.IncludeText) return Denied();
            if (target.IsGrok)
            {
                if (!_endpoints.Configured(target.AgentId)) return Unavailable();
                _endpoints.Register(target.AgentId, _settings.Diagnostics.Sanitizer);
            }
            else _ = target.OpenSecret(_settings.Current.Keys, _protector);
            await _creation.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ModuleResult? Apply(List<ChatWatch> rows, int? baseline)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Allowed()) return Denied();
                    var owned = rows.Where(Own).ToArray();
                    foreach (var previous in owned)
                    {
                        var request = previous.Requests.FirstOrDefault(r => r.RequestId == command.RequestId);
                        if (request is null) continue;
                        return previous.Peer == command.Peer && request.Duration == command.Duration &&
                            request.IgnoreOutgoing == command.IgnoreOutgoing && request.IncludeText == command.IncludeText
                            ? Receipt(previous, request) : ModuleResult.InvalidArguments();
                    }
                    var w = owned.FirstOrDefault(w => w.Live && w.Peer == command.Peer);
                    if (w is null)
                    {
                        if (!baseline.HasValue) return null;
                        w = new ChatWatch
                        {
                            WatchId = Guid.NewGuid(), AccountId = account, ClientId = context.ClientId,
                            KeyId = context.KeyId!, AgentId = target.AgentId, Peer = command.Peer, Position = baseline.Value,
                            Grok = target.IsGrok
                        };
                        rows.Add(w);
                    }
                    var now = Now;
                    w.KeyId = context.KeyId!;
                    w.OwnerTaskId = null;
                    var receipt = new WatchRequest(command.RequestId, command.Duration, now,
                        command.Duration is int seconds ? now.AddSeconds(seconds) : null, w.State,
                        command.IgnoreOutgoing, command.IncludeText);
                    w.Requests.Add(receipt);
                    return Receipt(w, receipt);
                }
                if (Transaction(rows => Apply(rows, null)) is { } previous) return previous;
                string? cursor = null;
                int baseline;
                do
                {
                    var page = await _session.GetHistoryAsync(new(command.Peer, 1, cursor, null, null), token,
                        context.CorrelationId, id => id == account && Allowed()).ConfigureAwait(false);
                    if (!page.IsSuccess || page.Value is null) return Modules.TelegramUserModule.ApiFailure(page);
                    baseline = page.Value.Messages.FirstOrDefault()?.Id ?? 0;
                    cursor = page.Value.NextCursor;
                } while (baseline == 0 && cursor is not null);
                return Transaction(rows => Apply(rows, baseline))!;
            }
            finally { _creation.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return Unavailable(); }
    }

    private static ModuleResult Receipt(ChatWatch w, WatchRequest request) => Ok(new
    {
        w.WatchId, peer_type = w.Peer.Type, peer_id = w.Peer.Id, request.StartedAt, request.ExpiresAt, request.State
    });

    private ModuleResult List(IEnumerable<ChatWatch> watches, WatchCommand command, ModuleExecutionContext context,
        long account, string agent)
    {
        var limit = command.Limit ?? context.Limits.PageSize;
        if (limit > context.Limits.MaxPageSize) return ModuleResult.InvalidArguments();
        lock (_pages)
        {
            var index = 0;
            if (command.Cursor is Guid cursor)
            {
                if (!_pages.TryGetValue(cursor, out var page) || page.Until <= Now ||
                    page.Account != account || page.Client != context.ClientId || page.Key != context.KeyId || page.Agent != agent)
                    return ModuleResult.InvalidArguments();
                index = page.Index;
            }
            var slice = watches.Skip(index).Take(limit + 1).ToArray();
            Guid? next = null;
            if (slice.Length > limit)
            {
                if (_pages.Count >= 256) _pages.Remove(_pages.MinBy(p => p.Value.Until).Key);
                next = Guid.NewGuid();
                _pages[next.Value] = new(account, context.ClientId, context.KeyId, agent, index + limit, Now.AddMinutes(15));
            }
            return Ok(new
            {
                watches = slice.Take(limit).Select(w => new
                {
                    w.WatchId, peer_type = w.Peer.Type, peer_id = w.Peer.Id, w.Current.StartedAt,
                    w.Current.ExpiresAt, w.State, w.LastDeliveredAt, pending_count = w.Queue.Count,
                    last_error_code = w.DeliveryError ?? w.ReadError
                }),
                next_cursor = next
            });
        }
    }
}
