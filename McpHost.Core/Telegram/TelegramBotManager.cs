namespace McpHost.Core.Telegram;

public sealed class TelegramBotManager
{
    private readonly TelegramBotTokenStore _store;
    private readonly TelegramApiGate _gate;
    private readonly ITelegramBotConnectionFactory _factory;
    private TelegramBotIdentity? _identity;
    private TelegramApiError _lastError;
    private DateTimeOffset? _lastSuccessAt;
    private readonly Func<string> _tokenSlot;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TelegramUpdatesCache<TelegramBotIncomingMessage>> _updates = new();

    public TelegramBotManager(TelegramBotTokenStore store, TelegramApiGate gate,
        ITelegramBotConnectionFactory? factory = null, Func<string>? tokenSlot = null)
    {
        _store = store;
        _gate = gate;
        _factory = factory ?? new TelegramBotConnectionFactory();
        _tokenSlot = tokenSlot ?? (() => "hermes");
    }

    public bool Configured
    {
        get
        {
            var slot = _tokenSlot();
            return Settings.TelegramBotSettings.ValidSlot(slot) && _store.HasToken(slot);
        }
    }
    public TelegramBotIdentity? Identity => _identity;
    public TelegramApiError LastError => _lastError;
    public DateTimeOffset? LastSuccessAt => _lastSuccessAt;
    public TelegramGateStatus GateStatus => _gate.Status;

    private int _receiver;
    private readonly object _connectionLock = new();
    private ITelegramBotConnection? _active;
    private string? _activeToken;
    internal TelegramBotManager ForSlot(string slot) => new(_store, _gate, _factory, () => slot);
    internal string? Token() => _store.Load(_tokenSlot());
    internal TelegramApiGate Gate => _gate;
    internal ITelegramBotConnection Connect(string token)
    {
        lock (_connectionLock)
        {
            if (_activeToken != token)
            {
                _active = _factory.Create(token);
                _activeToken = token;
            }
            return _active!;
        }
    }
    internal bool TryStartReceiver() => Interlocked.CompareExchange(ref _receiver, 1, 0) == 0;
    internal void EndReceiver() => Interlocked.Exchange(ref _receiver, 0);

    // Internal consumption only: a durable Hermes job queue must call AcknowledgeThroughAsync
    // after accepting each update before Bot API offset is allowed to advance.
    public Task<TelegramApiResult<TelegramUpdatesPage<TelegramBotIncomingMessage>>> GetUpdatesAsync(
        long? afterId = null, int limit = TelegramUpdatesCache<TelegramBotIncomingMessage>.MaxPageSize,
        CancellationToken cancellationToken = default)
        => Volatile.Read(ref _receiver) != 0
            ? Task.FromResult(new TelegramApiResult<TelegramUpdatesPage<TelegramBotIncomingMessage>>(TelegramApiError.ApiFailed))
            : UpdatesForSlot(_tokenSlot()).GetAsync(afterId, limit, cancellationToken);

    public Task<bool> AcknowledgeThroughAsync(long updateId, CancellationToken cancellationToken = default)
        => UpdatesForSlot(_tokenSlot()).AcknowledgeThroughAsync(updateId, cancellationToken);

    private TelegramUpdatesCache<TelegramBotIncomingMessage> UpdatesForSlot(string slot) =>
        _updates.GetOrAdd(slot, name => new(_gate, (offset, token) => FetchUpdatesAsync(name, offset, token)));

    private async Task<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>> FetchUpdatesAsync(
        string slot, long offset, CancellationToken cancellationToken)
    {
        var token = _store.Load(slot) ?? throw new TelegramAuthenticationRequiredException();
        if (offset > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(offset));
        return await Connect(token).GetUpdatesAsync((int)offset,
            TelegramUpdatesCache<TelegramBotIncomingMessage>.MaxPageSize, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TelegramApiResult<TelegramBotIdentity>> GetMeAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return new(TelegramApiError.SessionRevoked);
        ITelegramBotConnection connection;
        try
        {
            var token = _store.Load(_tokenSlot());
            if (token is null) return new(TelegramApiError.SessionRevoked);
            connection = Connect(token);
        }
        catch (Exception) { _lastError = TelegramApiError.ApiFailed; return new(TelegramApiError.ApiFailed); }
        var result = await _gate.ExecuteAsync(connection.GetMeAsync, cancellationToken).ConfigureAwait(false);
        _lastError = result.Error;
        if (result.IsSuccess && result.Value is { } identity)
        {
            _identity = identity;
            _lastSuccessAt = DateTimeOffset.UtcNow;
        }
        return result;
    }
}
