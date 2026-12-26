namespace McpHost.Core.Telegram;

/// <summary>
/// One consumer's bounded, in-memory update cache. A fetch occurs only when a caller asks for updates.
/// The caller supplies the bot API fetcher and owns durable job acknowledgement.
/// </summary>
public sealed class TelegramUpdatesCache<T>(TelegramApiGate apiGate,
    Func<long, CancellationToken, Task<IReadOnlyList<TelegramUpdate<T>>>> fetch,
    Func<DateTimeOffset>? utcNow = null, long initialOffset = 0, bool longPoll = false)
{
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromHours(24);
    public const int MaxCachedUpdates = 1000;
    public const int MaxPageSize = 100;

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly SortedDictionary<long, TelegramUpdate<T>> _updates = [];
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private long _lastFetchedId;
    private long _acknowledgedId = initialOffset;
    private DateTimeOffset? _lastAccess;

    public async Task<TelegramApiResult<TelegramUpdatesPage<T>>> GetAsync(long? afterId = null,
        int limit = MaxPageSize, CancellationToken cancellationToken = default)
    {
        if (afterId is < 0 || limit is < 1 or > MaxPageSize)
            throw new ArgumentOutOfRangeException(afterId is < 0 ? nameof(afterId) : nameof(limit));

        try { await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(TelegramApiError.Cancelled); }

        try
        {
            var now = _utcNow();
            if (_lastAccess is { } previous && now - previous >= IdleLifetime)
            {
                _updates.Clear();
                _lastFetchedId = 0;
            }
            _lastAccess = now;

            // Bot API treats offset > update_id as confirmation. Only an explicit acknowledgement,
            // made after the consumer durably accepts an update, may advance this offset.
            var fetched = await apiGate.ExecuteAsync(token => fetch(checked(_acknowledgedId + 1), token),
                cancellationToken, longPoll: longPoll).ConfigureAwait(false);
            if (!fetched.IsSuccess) return new(fetched.Error, retryAfterSeconds: fetched.RetryAfterSeconds);
            if (fetched.Value is null) return new(TelegramApiError.ApiFailed);

            foreach (var update in fetched.Value.OrderBy(item => item.UpdateId))
            {
                if (update.UpdateId <= _acknowledgedId) continue;
                _updates.TryAdd(update.UpdateId, update);
                _lastFetchedId = Math.Max(_lastFetchedId, update.UpdateId);
                while (_updates.Count > MaxCachedUpdates) _updates.Remove(_updates.First().Key);
            }

            var rows = _updates.Values.Where(item => afterId is null || item.UpdateId > afterId)
                .Take(limit + 1).ToArray();
            var hasMore = rows.Length > limit;
            var page = rows.Take(limit).ToArray();
            return new(new TelegramUpdatesPage<T>(page,
                page.Length == 0 ? afterId : page[^1].UpdateId, hasMore));
        }
        finally { _refresh.Release(); }
    }

    /// <summary>Call only after the consuming job has been durably accepted.</summary>
    public async Task<bool> AcknowledgeThroughAsync(long updateId, CancellationToken cancellationToken = default)
    {
        if (updateId < 0) return false;
        try { await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (updateId > _lastFetchedId) return false;
            if (updateId <= _acknowledgedId) return true;
            _acknowledgedId = updateId;
            foreach (var key in _updates.Keys.TakeWhile(key => key <= updateId).ToArray())
                _updates.Remove(key);
            return true;
        }
        finally { _refresh.Release(); }
    }
}

public sealed record TelegramUpdate<T>(long UpdateId, T Payload)
{
    public override string ToString() => $"Telegram update {UpdateId} [PAYLOAD REDACTED]";
}

public sealed record TelegramUpdatesPage<T>(IReadOnlyList<TelegramUpdate<T>> Updates,
    long? NextAfterId, bool HasMore)
{
    public override string ToString() => $"Telegram updates: {Updates.Count} [PAYLOAD REDACTED]";
}
