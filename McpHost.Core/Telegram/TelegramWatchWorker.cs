using System.Globalization;
using System.Collections.Concurrent;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed partial class TelegramWatchService
{
    private CancellationTokenSource? _lifetime;
    private Task? _worker;
    private long _readAfterTicks;
    private DateTimeOffset ReadAfter => new(Interlocked.Read(ref _readAfterTicks), TimeSpan.Zero);
    private void DeferReads(int? seconds)
    {
        var until = Now.AddSeconds(Math.Max(1, seconds ?? 30)).UtcTicks;
        long previous;
        do
        {
            previous = Interlocked.Read(ref _readAfterTicks);
            if (previous >= until) return;
        } while (Interlocked.CompareExchange(ref _readAfterTicks, until, previous) != previous);
    }
    // Only the delivery timer schedules work. Each watch has at most one outstanding send loop.
    private readonly Dictionary<Guid, Task> _inFlight = [];
    // Only a short-lived hot cache. A restart re-reads allowed messages, never a plaintext spool.
    private sealed record CachedBatch(DateTimeOffset Until, Dictionary<int, TelegramMessageSummary> Items);
    private readonly ConcurrentDictionary<Guid, CachedBatch> _content = new();

    internal void Start()
    {
        if (_lifetime is not null) return;
        _lifetime = new();
        var token = _lifetime.Token;
        _worker = Task.WhenAll(Task.Run(() => LoopAsync(true, token)), Task.Run(() => LoopAsync(false, token)));
    }

    internal async Task StopAsync()
    {
        if (_lifetime is null) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _worker!.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await Task.WhenAll(_inFlight.Values).ConfigureAwait(false);
        _inFlight.Clear();
        _content.Clear();
        _lifetime.Dispose();
        _lifetime = null;
        lock (_pages) _pages.Clear();
        if (_store.Exists)
            _store.Update(rows =>
            {
                foreach (var w in rows.Where(w => w.Live)) w.State = "paused";
                return true;
            });
    }

    public async ValueTask DisposeAsync()
    {
        _settings.SettingsChanged -= PolicyChanged;
        await StopAsync().ConfigureAwait(false);
        _adapter.Dispose();
    }

    private async Task LoopAsync(bool poll, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _clock);
        var nextPoll = DateTimeOffset.MinValue;
        do
        {
            try
            {
                if (!_store.Exists || !_settings.Current.Configuration.Modules.TelegramUser) continue;
                if (!poll) ScheduleDeliveries(token);
                else if (Now >= nextPoll)
                {
                    nextPoll = Now.AddSeconds(8);
                    await PollAsync(token).ConfigureAwait(false);
                    // One extra read inside an open window catches bursts crossing a poll boundary.
                    if (Transaction(rows => rows.Any(w => w.Grok && w.Live &&
                        w.Queue.LastOrDefault() is { Sealed: false } tail && tail.NextAttempt > Now.AddSeconds(3))))
                        nextPoll = Now.AddSeconds(3);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception) { /* Keep the last committed transaction. Never log payloads or raw exceptions. */ }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    internal async Task PollAsync(CancellationToken token = default)
    {
        if (!_settings.Current.Configuration.Modules.TelegramUser || Now < ReadAfter) return;
        if (!Transaction(rows => rows.Any(w => w.Live))) return;
        await _session.RetryForRequestAsync(token).ConfigureAwait(false);
        if (_session.ConnectedAccountId is not long account) return;
        var sources = Transaction(rows => rows.Where(w => w.Live && w.AccountId == account).ToArray());
        foreach (var group in sources.GroupBy(w => w.Peer))
        {
            token.ThrowIfCancellationRequested();
            if (Now < ReadAfter || _session.ConnectedAccountId != account) break;
            var ids = group.Select(w => w.WatchId).ToHashSet();
            var boundary = group.Min(w => w.Position);
            var collected = new SortedDictionary<int, TelegramMessageSummary>();
            string? cursor = null;
            string? error = null;
            bool Eligible(ChatWatch w) => w.Live && ids.Contains(w.WatchId);
            do
            {
                var page = await _session.GetHistoryAsync(new(group.Key, 99, cursor, null, null, MarkRead: false),
                    token, Guid.NewGuid().ToString("N"), current => current == account &&
                        _settings.Current.Configuration.Modules.TelegramUser && Transaction(rows => rows.Any(Eligible)))
                    .ConfigureAwait(false);
                if (!page.IsSuccess || page.Value is null)
                {
                    error = page.Error switch
                    {
                        TelegramApiError.FloodWait => "RATE_LIMITED",
                        TelegramApiError.PeerUnavailable => "FORBIDDEN",
                        TelegramApiError.SessionRevoked => "AUTH_REQUIRED",
                        TelegramApiError.Timeout => "TIMEOUT",
                        _ => "UPSTREAM_UNAVAILABLE"
                    };
                    if (page.Error == TelegramApiError.FloodWait)
                        DeferReads(page.RetryAfterSeconds);
                    break;
                }
                foreach (var message in page.Value.Messages.Where(m => m.Id > boundary))
                    collected.TryAdd(message.Id, message);
                cursor = page.Value.Messages.Any(m => m.Id <= boundary) ? null : page.Value.NextCursor;
            } while (cursor is not null);

            token.ThrowIfCancellationRequested();
            Transaction(rows =>
            {
                if (_session.ConnectedAccountId != account || !_settings.Current.Configuration.Modules.TelegramUser) return false;
                foreach (var w in rows.Where(Eligible))
                {
                    w.ReadError = error;
                    w.State = error is not null || w.BlockedRevision is not null ? "paused" : "active";
                    if (error is not null) continue; // A partial scan must never move the high-water mark.
                    foreach (var (id, message) in collected)
                    {
                        if (id <= w.Position) continue;
                        w.Position = id;
                        if (w.Current.IgnoreOutgoing && message.Outgoing) continue;
                        var date = DateTimeOffset.Parse(message.Date, CultureInfo.InvariantCulture).ToUniversalTime();
                        if (!w.Grok) w.Queue.Add(new(Guid.NewGuid(), id, date));
                        else EnqueueGrok(w, message, date);
                    }
                }
                return true;
            });
        }
    }

    private void EnqueueGrok(ChatWatch watch, TelegramMessageSummary message, DateTimeOffset date)
    {
        // Close the window five seconds after the first item, even in a busy chat.
        var tail = watch.Queue.LastOrDefault();
        if (tail is not { Sealed: false, Batch.Count: < 50 } || tail.NextAttempt <= Now)
        {
            tail = new(Guid.NewGuid(), message.Id, date, NextAttempt: Now.AddSeconds(5), Batch: []);
            watch.Queue.Add(tail);
        }
        var include = watch.Current.IncludeText != false && Receiver(_settings.Current, watch.ClientId, watch.KeyId)?.IncludeText == true;
        tail.Batch!.Add(new(message.Id, date, _session.OriginFor(watch.AccountId, watch.Peer, message), include, watch.OwnerTaskId));
        if (include && (_content.Count < 64 || _content.ContainsKey(tail.EventId)))
            _content.GetOrAdd(tail.EventId, _ => new(Now.AddMinutes(2), [])).Items[message.Id] = message;
    }

    private async Task<IReadOnlyList<GrokWatchMessage>?> PrepareBatchAsync(ChatWatch watch, PendingMessage head,
        TelegramWatchReceiver target, AppSettings app, Func<long, bool> allowed, CancellationToken token)
    {
        if (head.Batch is not { Count: > 0 } batch) return null;
        var result = new List<GrokWatchMessage>(batch.Count);
        var sanitizer = _settings.Diagnostics.Sanitizer;
        if (target.IncludeText) _endpoints.Register(watch.AgentId, sanitizer);
        _content.TryGetValue(head.EventId, out var cached);
        foreach (var item in batch)
        {
            token.ThrowIfCancellationRequested();
            TelegramMessageSummary? content = null;
            if (target.IncludeText && watch.Current.IncludeText != false && item.IncludeText &&
                cached?.Items.TryGetValue(item.MessageId, out content) != true)
            {
                if (Now < ReadAfter) return null;
                var read = await _session.GetMessageAsync(new(watch.Peer, item.MessageId), token,
                    watchAuthorized: allowed).ConfigureAwait(false);
                if (read.Error == TelegramApiError.FloodWait)
                    DeferReads(read.RetryAfterSeconds);
                if (!read.IsSuccess && read.Error != TelegramApiError.NotFound) return null;
                if (read.Value is { } found && found.Id == item.MessageId &&
                    _session.OriginFor(watch.AccountId, watch.Peer, found) == item.Origin)
                    content = found;
            }
            var task = item.OwnerTaskId == watch.OwnerTaskId ? watch.OwnerTaskId : null;
            var policy = item.Origin.Classify(watch.AccountId, app.Configuration.TelegramWatchCircles, task);
            var sender = content?.Sender;
            if (sender?.DisplayName is { } name) sender = sender with { DisplayName = sanitizer.Text(name) };
            result.Add(new(item.MessageId, item.MessageDate, policy, content is null ? null : sanitizer.Text(content.Text), sender));
        }
        return result;
    }

    internal IReadOnlyList<Task> ScheduleDeliveries(CancellationToken token = default)
    {
        foreach (var id in _inFlight.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
            _inFlight.Remove(id);
        var ids = Transaction(rows => rows.Where(w => Ready(w) && !_inFlight.ContainsKey(w.WatchId))
            .Select(w => w.WatchId).ToArray());
        var started = new List<Task>(ids.Length);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var task = RunDeliveryAsync(id, token);
            _inFlight.Add(id, task);
            started.Add(task);
        }
        return started;
    }

    private async Task RunDeliveryAsync(Guid id, CancellationToken token)
    {
        try { await DeliverWatchAsync(id, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* Preserve the unconfirmed event for the next tick, without logging private data. */ }
    }

    private bool Ready(ChatWatch w) => w.State == "active" && w.Queue.Count > 0 &&
        (w.Queue[0].NextAttempt is not { } next || next <= Now);

    private async Task DeliverWatchAsync(Guid id, CancellationToken token)
    {
        // Only one pump owns the head of a given watch. Slow adapters run independently.
        for (int i = 0; i < 100; i++)
        {
            token.ThrowIfCancellationRequested();
            var watch = Transaction(rows =>
            {
                var row = rows.Find(w => w.WatchId == id && Ready(w));
                if (row is { Grok: true }) row.Queue[0] = row.Queue[0] with { Sealed = true };
                return row;
            });
            if (watch is null) return;
            var app = _settings.Current;
            var target = Receiver(app, watch.ClientId, watch.KeyId);
            if (target is null || target.AgentId != watch.AgentId || target.IsGrok != watch.Grok || !app.Configuration.Modules.TelegramUser ||
                _session.ConnectedAccountId != watch.AccountId) return;
            var head = watch.Queue[0];
            var data = new TelegramWatchEvent(watch.Grok ? 2 : 1, "telegram_user.new_message", head.EventId, id, watch.AgentId,
                watch.Peer.Type, watch.Peer.Id, head.MessageId, head.MessageDate);
            bool Allowed(long account) => account == watch.AccountId && ReferenceEquals(app, _settings.Current) &&
                Transaction(rows => rows.Any(w => w.WatchId == id && Ready(w) && w.Queue[0].EventId == head.EventId &&
                    w.OwnerTaskId == watch.OwnerTaskId && w.Current == watch.Current));
            WatchDeliveryResult result;
            var revision = ReceiverRevision(target);
            try
            {
                if (watch.Grok)
                {
                    var messages = await PrepareBatchAsync(watch, head, target, app, Allowed, token).ConfigureAwait(false);
                    if (messages is null) result = new("READ_UNAVAILABLE", RetryAfter: ReadAfter - Now);
                    else
                    {
                        if (_session.ConnectedAccountId is not long current || !Allowed(current)) return;
                        result = await _grok.SendAsync(target, SecretValue.Empty, data with { Messages = messages }, token)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    var secret = target.OpenSecret(app.Keys, _protector);
                    if (_session.ConnectedAccountId is not long current || !Allowed(current)) return;
                    result = await _delivery.SendAsync(target, secret, data, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (System.Security.Cryptography.CryptographicException) { result = new("CREDENTIAL", true); }
            catch (FormatException) { result = new("CREDENTIAL", true); }
            catch (Exception) { result = new("CONNECTION"); }
            token.ThrowIfCancellationRequested();
            var more = Transaction(rows =>
            {
                var current = rows.Find(w => w.WatchId == id && w.Live);
                if (current is null || current.Queue.FirstOrDefault()?.EventId != head.EventId) return false;
                current.DeliveryError = result.Error;
                if (result.Error is null)
                {
                    current.LastDeliveredAt = Now;
                    current.Queue.RemoveAt(0);
                    return current.Queue.Count > 0;
                }
                if (result.Blocked)
                {
                    current.State = "paused";
                    current.BlockedRevision = revision;
                }
                var delay = TimeSpan.FromSeconds(head.Attempts switch { 0 => 5, 1 => 15, 2 => 60, _ => 300 });
                if (result.RetryAfter is TimeSpan suggested && suggested > delay) delay = suggested;
                current.Queue[0] = head with { Attempts = head.Attempts + 1,
                    NextAttempt = delay >= DateTimeOffset.MaxValue - Now ? DateTimeOffset.MaxValue : Now + delay };
                return false;
            });
            if (!more) return;
        }
    }
}
