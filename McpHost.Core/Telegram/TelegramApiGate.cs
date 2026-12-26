using TL;
using Telegram.Bot.Exceptions;

namespace McpHost.Core.Telegram;

/// <summary>One asynchronous gate shared by user and future bot API operations.</summary>
public sealed class TelegramApiGate
{
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private int _queueDepth;
    private int _lastError;
    private string _lastRpcToken = "";
    private int _lastRpcCode;
    private string _lastCorrelationId = "";

    public TelegramGateStatus Status => new(Volatile.Read(ref _queueDepth), (TelegramApiError)Volatile.Read(ref _lastError))
    { RpcCode = Volatile.Read(ref _lastRpcCode), RpcToken = Volatile.Read(ref _lastRpcToken), CorrelationId = Volatile.Read(ref _lastCorrelationId) };

    internal void RecordTimeout() => Volatile.Write(ref _lastError, (int)TelegramApiError.Timeout);

    public async Task<TelegramApiResult<T>> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default, string? correlationId = null, bool longPoll = false)
    {
        ArgumentNullException.ThrowIfNull(operation);
        Interlocked.Increment(ref _queueDepth);
        try
        {
            await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(TelegramApiError.Cancelled);
        }
        finally
        {
            Interlocked.Decrement(ref _queueDepth);
        }

        bool held = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = operation(cancellationToken);
            // A single bot long poll must not monopolize the shared Telegram session gate for 25 s.
            if (longPoll) { held = false; _mutex.Release(); }
            return new(await pending.ConfigureAwait(false));
        }
        catch (Exception exception)
        {
            var error = Map(exception, cancellationToken);
            if (error != TelegramApiError.Cancelled) Volatile.Write(ref _lastError, (int)error);
            var token = exception is RpcException rpc ? SafeToken(rpc.Message) : null;
            if (exception is RpcException failed)
            {
                Volatile.Write(ref _lastRpcCode, failed.Code);
                Volatile.Write(ref _lastRpcToken, token ?? "");
                Volatile.Write(ref _lastCorrelationId, correlationId ?? "");
            }
            return new(error, error == TelegramApiError.PeerUnavailable ? token : null,
                exception is ApiRequestException api ? api.Parameters?.RetryAfter :
                    error == TelegramApiError.FloodWait && token is not null ? RetrySeconds(token) : null);
        }
        finally
        {
            if (held) _mutex.Release();
        }
    }

    private static TelegramApiError Map(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is TelegramAuthenticationRequiredException) return TelegramApiError.SessionRevoked;
        if (exception is TelegramMessageNotFoundException) return TelegramApiError.NotFound;
        if (exception is TelegramMediaUnavailableException) return TelegramApiError.MediaUnavailable;
        if (exception is TelegramMediaTooLargeException) return TelegramApiError.MediaTooLarge;
        if (exception is TelegramPeerUnavailableException) return TelegramApiError.PeerUnavailable;
        if (exception is ApiRequestException bot)
        {
            if (bot.ErrorCode == 401) return TelegramApiError.SessionRevoked;
            if (bot.ErrorCode == 429) return TelegramApiError.FloodWait;
            if (bot.ErrorCode is >= 400 and < 500) return TelegramApiError.PeerUnavailable;
        }
        if (exception is RpcException rpc)
        {
            if (rpc.Message == "MESSAGE_ID_INVALID") return TelegramApiError.NotFound;
            if (rpc.Code == 420 || rpc.Message.StartsWith("FLOOD_WAIT", StringComparison.Ordinal) || rpc.Message.StartsWith("SLOWMODE_WAIT", StringComparison.Ordinal)) return TelegramApiError.FloodWait;
            if (rpc.Code == 401) return TelegramApiError.SessionRevoked;
            if (rpc.Code is 400 or 403 or 406) return TelegramApiError.PeerUnavailable;
        }
        if (exception is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } ||
            exception is HttpRequestException { InnerException: System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.NetworkUnreachable } })
            return TelegramApiError.NotSent;
        if (exception is TimeoutException) return TelegramApiError.Timeout;
        if (exception is OperationCanceledException) return cancellationToken.IsCancellationRequested
            ? TelegramApiError.Cancelled : TelegramApiError.Timeout;
        return TelegramApiError.ApiFailed;
    }

    internal static string? SafeToken(string? message) => !string.IsNullOrEmpty(message) &&
        message.Length <= 80 && message.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
        ? message : null;

    internal static int? RetrySeconds(string token)
    {
        foreach (var prefix in new[] { "FLOOD_WAIT_", "SLOWMODE_WAIT_" })
            if (token.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(token.AsSpan(prefix.Length), out var seconds) && seconds >= 0)
                return seconds;
        return null;
    }
}

public enum TelegramApiError { None, FloodWait, Timeout, SessionRevoked, Cancelled, ApiFailed, PeerUnavailable, NotFound, NotSent, MediaUnavailable, MediaTooLarge }
public sealed class TelegramMessageNotFoundException : Exception;

// Fixed messages only. Raw Telegram exceptions may contain credentials or message content.
public sealed record TelegramGateStatus(int QueueDepth, TelegramApiError LastError)
{
    public int RpcCode { get; init; }
    public string RpcToken { get; init; } = "";
    public string CorrelationId { get; init; } = "";
    public string LastErrorCode => LastError == TelegramApiError.None ? "" : LastError.ToString();
    public string LastErrorMessage => LastError switch
    {
        TelegramApiError.FloodWait => "Telegram rate limit; retry later.",
        TelegramApiError.Timeout => "Telegram request timed out.",
        TelegramApiError.SessionRevoked => "Telegram authentication required.",
        TelegramApiError.ApiFailed => "Telegram request failed.",
        TelegramApiError.PeerUnavailable => "Telegram peer unavailable.",
        TelegramApiError.NotFound => "Telegram message not found.",
        _ => ""
    };
}

public sealed record TelegramApiResult<T>
{
    public T? Value { get; }
    public TelegramApiError Error { get; }
    public string? Reason { get; }
    public int? RetryAfterSeconds { get; }
    public bool IsSuccess => Error == TelegramApiError.None;
    public TelegramApiResult(T value) => Value = value;
    public TelegramApiResult(TelegramApiError error, string? reason = null, int? retryAfterSeconds = null)
    { Error = error; Reason = reason; RetryAfterSeconds = retryAfterSeconds; }
}
