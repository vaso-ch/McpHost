using System.Security.Cryptography;

namespace McpHost.Core.Telegram;

/// <summary>Local session lifecycle and the shared Telegram API gate.</summary>
public sealed class TelegramSessionManager(TelegramStore store, ITelegramConnectionFactory? factory = null,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    public static readonly TimeSpan AutomaticRetryDelay = TimeSpan.FromSeconds(30);
    private readonly ITelegramConnectionFactory _factory = factory ?? new WTelegramConnectionFactory();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly TelegramApiGate _apiGate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private ITelegramConnection? _connection;
    private TelegramDialogCatalog? _catalog;
    private ProtectedTelegramSession? _session;
    private IDisposable? _lease;
    private volatile TelegramStatus _status = new("needs_auth");
    private bool _disposed;
    private volatile bool _suspended;
    private int _automaticRetrying;
    private long _nextAutomaticRetryUtcTicks;
    private long _lastSuccessUtcTicks;
    private long _lastConnectedAccount;
    public TelegramApiGate ApiGate => _apiGate;
    public long? ConnectedAccountId => _status.State == "connected" &&
        _connection is { IsConnected: true, AccountId: > 0 } connection ? connection.AccountId : null;
    // Retain the verified identity for local listing/cancellation during a transient disconnect.
    internal long? WatchOwnerAccountId => ConnectedAccountId ??
        (Status.State == "disconnected" && Interlocked.Read(ref _lastConnectedAccount) is > 0 and var id ? id : null);
    public DateTimeOffset? LastSuccessAt => Interlocked.Read(ref _lastSuccessUtcTicks) is var ticks && ticks != 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    public TelegramStatus Status => (_session?.PersistenceFailed == true
        ? new("needs_auth", TelegramError.StorageUnavailable)
        : _status.State == "connected" && _connection?.IsConnected != true
        ? new("disconnected") : _status) with { Gate = _apiGate.Status };
    public int? AutomaticRetryAfterSeconds
    {
        get
        {
            var remaining = Interlocked.Read(ref _nextAutomaticRetryUtcTicks) - _time.GetUtcNow().UtcTicks;
            return remaining > 0 ? (int)Math.Ceiling(TimeSpan.FromTicks(remaining).TotalSeconds) : null;
        }
    }

    public async Task ConfigureAsync(TelegramSettings settings)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!settings.IsValid) { _status = new("needs_auth", TelegramError.NotConfigured); return; }
            Interlocked.Exchange(ref _lastConnectedAccount, 0);
            await DisconnectAsync().ConfigureAwait(false);
            using var lease = store.Acquire();
            // Changing API credentials invalidates the library's inner session encryption key.
            store.ClearSession();
            store.SaveSettings(settings);
            _status = new("needs_auth");
        }
        catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
        finally { _lifecycle.Release(); }
    }

    public Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        _suspended = false;
        return ConnectAsync(null, true, cancellationToken);
    }
    // Explicit handoff after a local interactive login. Startup still honors RestoreOnStartup.
    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        _suspended = false;
        return ConnectAsync(null, false, cancellationToken);
    }
    public Task LoginAsync(ITelegramLoginPrompt prompt, CancellationToken cancellationToken = default)
    {
        _suspended = false;
        return ConnectAsync(prompt, false, cancellationToken);
    }

    // A tool request can restore a saved session even when startup restore was not opted into.
    // Throttle unsuccessful attempts; never prompt, retry a revoked session, or override Disconnect.
    public async Task RetryForRequestAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetryForRequest() || AutomaticRetryAfterSeconds is not null ||
            Interlocked.CompareExchange(ref _automaticRetrying, 1, 0) != 0) return;
        try
        {
            if (!CanRetryForRequest() || AutomaticRetryAfterSeconds is not null) return;
            await ConnectAsync(null, false, cancellationToken, waitForLifecycle: true).ConfigureAwait(false);
            Interlocked.Exchange(ref _nextAutomaticRetryUtcTicks, !cancellationToken.IsCancellationRequested && Status.State == "disconnected"
                ? _time.GetUtcNow().Add(AutomaticRetryDelay).UtcTicks : 0);
        }
        finally { Volatile.Write(ref _automaticRetrying, 0); }
    }

    private bool CanRetryForRequest()
    {
        if (_suspended || _disposed) return false;
        var status = Status;
        if (status.State == "disconnected") return true;
        if (status.State != "needs_auth" || status.Error is TelegramError.NotConfigured or
            TelegramError.StorageUnavailable or TelegramError.Reconfigure or TelegramError.SessionRevoked) return false;
        try { return store.HasSession; }
        catch (Exception) { return false; }
    }

    private async Task ConnectAsync(ITelegramLoginPrompt? prompt, bool startup, CancellationToken cancellationToken,
        bool waitForLifecycle = false)
    {
        if (waitForLifecycle) await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        else if (!await _lifecycle.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var restoringSavedSession = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Status.State == "connected") return;
            await DisconnectAsync().ConfigureAwait(false);
            _lease = store.Acquire();
            var settings = store.LoadSettings();
            if (settings is null) { _status = new("needs_auth", TelegramError.NotConfigured); return; }
            if (startup && (!settings.RestoreOnStartup || !store.HasSession)) { _status = new("needs_auth"); return; }
            if (prompt is null && !store.HasSession) { _status = new("needs_auth"); return; }
            restoringSavedSession = prompt is null;
            _session = store.OpenSession();
            _session.Failed += PersistenceFailed;
            _status = new("connecting");
            // Library config callbacks may block on the local prompt; never run them on the UI thread.
            timeout.Token.ThrowIfCancellationRequested();
            _connection = _factory.Create(settings, _session, prompt, timeout.Token);
            var connection = _connection;
            var login = Task.Run(() => _apiGate.ExecuteAsync(async token =>
            {
                await connection.LoginAsync(token).ConfigureAwait(false);
                return true;
            }, timeout.Token), CancellationToken.None);
            TelegramApiResult<bool> outcome;
            try { outcome = await login.WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch
            {
                timeout.Cancel();
                _session.StopSaving();
                await DisconnectClientAsync().ConfigureAwait(false);
                // Observe the worker after cancellation; it must finish before releasing the store lease.
                try { await login.ConfigureAwait(false); } catch (Exception) { }
                throw;
            }
            if (!outcome.IsSuccess)
            {
                if (outcome.Error == TelegramApiError.SessionRevoked)
                {
                    await DisconnectClientAsync().ConfigureAwait(false);
                    try { store.ClearSession(); _status = new("needs_auth", TelegramError.SessionRevoked); }
                    catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
                }
                else _status = new(restoringSavedSession ? "disconnected" : "needs_auth", outcome.Error switch
                {
                    TelegramApiError.FloodWait => TelegramError.FloodWait,
                    TelegramApiError.Timeout => TelegramError.Timeout,
                    TelegramApiError.Cancelled => cancellationToken.IsCancellationRequested ? TelegramError.Cancelled : TelegramError.Timeout,
                    _ => TelegramError.LoginFailed
                });
                if (outcome.Error == TelegramApiError.Cancelled && !cancellationToken.IsCancellationRequested) _apiGate.RecordTimeout();
                return;
            }
            if (_session.PersistenceFailed) throw new IOException();
            if (_connection?.IsConnected != true) { _status = new("disconnected", TelegramError.LoginFailed); return; }
            Interlocked.Exchange(ref _lastConnectedAccount, connection.AccountId);
            _status = new("connected");
            Interlocked.Exchange(ref _nextAutomaticRetryUtcTicks, 0);
            Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        }
        catch (TelegramAuthenticationRequiredException)
        {
            await DisconnectClientAsync().ConfigureAwait(false);
            try { if (_lease is not null) store.ClearSession(); _status = new("needs_auth", TelegramError.SessionRevoked); }
            catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
        }
        catch (OperationCanceledException) { if (!cancellationToken.IsCancellationRequested) _apiGate.RecordTimeout(); _status = new(restoringSavedSession ? "disconnected" : "needs_auth", cancellationToken.IsCancellationRequested ? TelegramError.Cancelled : TelegramError.Timeout); }
        catch (CryptographicException) { _status = new("needs_auth", TelegramError.Reconfigure); }
        catch (IOException) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
        catch (Exception) { _status = new(restoringSavedSession ? "disconnected" : "needs_auth", TelegramError.LoginFailed); }
        finally
        {
            if (_status.State != "connected") await DisconnectAsync().ConfigureAwait(false);
            _lifecycle.Release();
        }
    }

    public async Task<TelegramApiResult<TelegramUserProfile>> GetMeAsync(CancellationToken cancellationToken = default)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(connection.GetMeAsync, cancellationToken).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
            {
                await DisconnectClientAsync().ConfigureAwait(false);
                try { if (_lease is not null) store.ClearSession(); _status = new("needs_auth", TelegramError.SessionRevoked); }
                catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
                await DisconnectAsync().ConfigureAwait(false);
            }
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }
    internal Task<TelegramApiResult<IReadOnlyList<TelegramBotPeer>>> ListBotContactsAsync(CancellationToken token)
        => ReadDialogsAsync((connection, ct) => connection.ListBotContactsAsync(ct), token);

    public Task<TelegramApiResult<TelegramDialogPage>> ListDialogsAsync(
        TelegramDialogQuery query, CancellationToken cancellationToken = default)
        => ReadDialogsAsync((connection, token) => connection.ListDialogsAsync(query, token), cancellationToken);

    public Task<TelegramApiResult<TelegramCatalogPage>> ListAllDialogsAsync(string clientId, int limit,
        string? cursor, CancellationToken cancellationToken = default)
        => ReadDialogsAsync((connection, token) => (_catalog ??= new(_time))
            .ReadAsync(connection, clientId, limit, cursor, token), cancellationToken);

    private async Task<TelegramApiResult<T>> ReadDialogsAsync<T>(
        Func<ITelegramConnection, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => read(connection, token),
                cancellationToken).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
            {
                await DisconnectClientAsync().ConfigureAwait(false);
                try { if (_lease is not null) store.ClearSession(); _status = new("needs_auth", TelegramError.SessionRevoked); }
                catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
                await DisconnectAsync().ConfigureAwait(false);
            }
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }
    public async Task<TelegramApiResult<IReadOnlyList<TelegramFolderSummary>>> ListFoldersAsync(CancellationToken cancellationToken = default)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(connection.ListFoldersAsync, cancellationToken).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked) await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }
    public async Task<TelegramApiResult<TelegramMessagePage>> GetHistoryAsync(
        TelegramHistoryQuery query, CancellationToken cancellationToken = default, string? correlationId = null,
        Func<long, bool>? watchAuthorized = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token =>
                watchAuthorized is null || watchAuthorized(connection.AccountId)
                    ? connection.GetHistoryAsync(query, token) : throw new TelegramPeerUnavailableException(),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<TelegramApiResult<TelegramMessageSummary>> GetMessageAsync(
        TelegramGetMessageQuery query, CancellationToken cancellationToken = default, string? correlationId = null,
        Func<long, bool>? watchAuthorized = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => watchAuthorized is null || watchAuthorized(connection.AccountId)
                    ? connection.GetMessageAsync(query, token) : throw new TelegramPeerUnavailableException(),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<TelegramApiResult<TelegramDownloadedMedia>> DownloadMediaAsync(
        TelegramDownloadMediaQuery query, Stream? output, long maxBytes,
        CancellationToken cancellationToken = default, string? correlationId = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var result = await _apiGate.ExecuteAsync(token =>
                _connection.DownloadMediaAsync(query, output, maxBytes, token),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<TelegramApiResult<TelegramDeleteReceipt>> DeleteMessageAsync(
        TelegramDeleteMessageQuery query, CancellationToken cancellationToken = default, string? correlationId = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => connection.DeleteMessageAsync(query, token),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<TelegramApiResult<TelegramBulkDeleteReceipt>> BulkDeleteMessagesAsync(
        TelegramBulkDeleteQuery query, CancellationToken cancellationToken = default, string? correlationId = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => connection.BulkDeleteMessagesAsync(query, token),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess && result.Value?.Status == "deleted")
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<TelegramApiResult<TelegramSearchPage>> SearchMessagesAsync(
        TelegramSearchQuery query, CancellationToken cancellationToken = default, string? correlationId = null)
    {
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => connection.SearchMessagesAsync(query, token),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }
    internal WatchOrigin OriginFor(long? account, TelegramPeer peer, TelegramMessageSummary message)
    {
        var origin = WatchOrigin.From(message);
        if (account is not long id || !origin.Outgoing || origin.Id != id) return origin;
        try { if (!store.SentByHost(id, peer, message.Id)) return origin; }
        catch (Exception) { /* Unknown provenance never grants the owner label. */ }
        return origin with { Indirect = true };
    }

    public async Task<TelegramApiResult<TelegramSendReceipt>> SendMessageAsync(
        TelegramSendQuery query, CancellationToken cancellationToken = default, string? correlationId = null)
    {
        // Reconnect before a write, but never replay a write whose outcome is unknown.
        await RetryForRequestAsync(cancellationToken).ConfigureAwait(false);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || Status.State != "connected" || _connection is null)
                return new(UnavailableError);
            var connection = _connection;
            var result = await _apiGate.ExecuteAsync(token => connection.SendMessageAsync(query, token),
                cancellationToken, correlationId).ConfigureAwait(false);
            if (result.Value?.MessageId is > 0 and int sentId)
            {
                try { store.RememberHostSend(connection.AccountId, query.Peer, sentId); }
                catch (Exception) { /* Never replay an already completed send on a local storage failure. */ }
            }
            if (result.Error == TelegramApiError.SessionRevoked)
                await RevokeSessionAsync().ConfigureAwait(false);
            else if (result.IsSuccess)
                Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            else if (result.Error is TelegramApiError.ApiFailed or TelegramApiError.Timeout)
                _status = new("disconnected");
            return result;
        }
        finally { _lifecycle.Release(); }
    }
    private async Task RevokeSessionAsync()
    {
        await DisconnectClientAsync().ConfigureAwait(false);
        try { if (_lease is not null) store.ClearSession(); _status = new("needs_auth", TelegramError.SessionRevoked); }
        catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
        await DisconnectAsync().ConfigureAwait(false);
    }
    private TelegramApiError UnavailableError => Status.State == "disconnected"
        ? TelegramApiError.ApiFailed : TelegramApiError.SessionRevoked;
    // Stop host-owned access without deleting the protected session; re-enable can restore it.
    public async Task SuspendAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
            _suspended = true;
            _status = new("needs_auth");
        }
        finally { _lifecycle.Release(); }
    }
    public async Task LogoutAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _lastConnectedAccount, 0);
            await DisconnectClientAsync().ConfigureAwait(false);
            _lease ??= store.Acquire();
            store.ClearSession();
            _suspended = true;
            _status = new("needs_auth");
        }
        catch (Exception) { _status = new("needs_auth", TelegramError.StorageUnavailable); }
        finally { _lease?.Dispose(); _lease = null; _lifecycle.Release(); }
    }

    private void PersistenceFailed() => _status = new("needs_auth", TelegramError.StorageUnavailable);
    private async Task DisconnectClientAsync()
    {
        _session?.StopSaving();
        var connection = _connection;
        _connection = null;
        _catalog = null;
        if (connection is not null) try { await connection.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        _session?.Dispose();
        _session = null;
    }
    private async Task DisconnectAsync()
    {
        await DisconnectClientAsync().ConfigureAwait(false);
        _lease?.Dispose(); _lease = null;
    }
    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await DisconnectAsync().ConfigureAwait(false); _status = new("needs_auth"); }
        finally { _lifecycle.Release(); }
    }
}
