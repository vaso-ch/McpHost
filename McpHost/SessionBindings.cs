using System.Collections.Immutable;
using System.Security.Claims;
using McpHost.Core.Settings;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace McpHost;

// Only key IDs and cancellation sources are retained across HTTP requests.
internal sealed class SessionBindings : IDisposable, ISessionDirectory
{
    private readonly SettingsService _settings;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private bool _closed;
    private int _reserved;
    private sealed record Entry(string KeyId, string ClientId, DateTimeOffset ConnectedAt, CancellationTokenSource Cancellation);

    public SessionBindings(SettingsService settings)
    {
        _settings = settings;
        settings.KeyRevoked += Revoke;
    }

    public ImmutableArray<SessionSummary> ListSessions()
    {
        var keys = _settings.Capture().Settings.Keys;
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (_closed) return [];
            return _sessions.Values.Where(entry => !entry.Cancellation.IsCancellationRequested &&
                keys.Any(key => key.KeyId == entry.KeyId && !key.Revoked && (key.ExpiresAt is null || key.ExpiresAt > now)))
                .Select(entry => new SessionSummary(entry.ClientId, entry.KeyId, "active", entry.ConnectedAt))
                .ToImmutableArray();
        }
    }

    public sealed class Reservation(SessionBindings owner) : IDisposable
    {
        internal bool Pending = true;
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!Pending) return;
                Pending = false;
                owner._reserved--;
            }
        }
    }

    public Reservation? Reserve()
    {
        lock (_gate)
        {
            if (_closed || _sessions.Count + _reserved >= McpGateway.MaximumSessions) return null;
            _reserved++;
            return new Reservation(this);
        }
    }

    public bool TryGetCancellation(string sessionId, string keyId, out CancellationToken token)
    {
        lock (_gate)
        {
            if (!_closed && _sessions.TryGetValue(sessionId, out var entry) &&
                entry.KeyId == keyId && !entry.Cancellation.IsCancellationRequested)
            {
                token = entry.Cancellation.Token;
                return true;
            }
            token = default;
            return false;
        }
    }

    public Task RunAsync(HttpContext http, McpServer server, CancellationToken token)
    {
        var id = server.SessionId ?? throw new InvalidOperationException("Session unavailable.");
        var keyId = http.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var authenticated = _settings.Authenticate(McpGateway.Bearer(http));
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            // Recheck inside registration lock to close the initialize/revoke race.
            if (_closed || http.Items[typeof(SessionBindings)] is not Reservation { Pending: true } reservation ||
                (authenticated = _settings.Authenticate(McpGateway.Bearer(http)))?.KeyId != keyId)
            {
                cancellation.Dispose();
                http.Abort();
                return RejectAsync(server);
            }
            reservation.Pending = false;
            _reserved--;
            _sessions.Add(id, new(keyId, authenticated!.ClientId, DateTimeOffset.UtcNow, cancellation));
        }
        return RunCoreAsync(id, server, cancellation, token);
    }

    private static async Task RejectAsync(McpServer server)
    {
        await server.DisposeAsync();
        throw new InvalidOperationException("Session unavailable.");
    }

    private async Task RunCoreAsync(string id, McpServer server, CancellationTokenSource cancellation, CancellationToken sdkClosed)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, sdkClosed);
        try { await server.RunAsync(lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lock (_gate) _sessions.Remove(id);
            cancellation.Dispose();
        }
    }

    private void Revoke(KeyRevocation revocation)
    {
        Entry[] entries;
        lock (_gate) entries = _sessions.Values.Where(x => x.KeyId == revocation.KeyId).ToArray();
        Cancel(entries);
    }

    public void Close()
    {
        Entry[] entries;
        lock (_gate) { _closed = true; entries = _sessions.Values.ToArray(); }
        Cancel(entries);
    }

    private static void Cancel(IEnumerable<Entry> entries)
    {
        foreach (var entry in entries)
            try { entry.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { } // Best-effort shutdown; never propagate callback diagnostics.
    }

    public void Dispose() { _settings.KeyRevoked -= Revoke; Close(); }
}
