using McpHost.Core.Diagnostics;
using System.Collections.Immutable;

namespace McpHost.Core.Settings;

/// <summary>Owns one in-process effective settings snapshot. No listener or sessions are created.</summary>
public sealed class SettingsService
{
    private readonly object _sync = new();
    private readonly SettingsStore _store;
    private readonly TimeProvider _time;
    private AppSettings _desired = new();
    private AppSettings _effective = new();
    private bool _loaded;
    private long _revision;

    public SettingsService(SettingsStore store, TimeProvider? time = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
    }

    public DiagnosticsHub Diagnostics => _store.Diagnostics;
    public string? StorageDirectory => _store.DirectoryPath;
    public event Action<KeyRevocation>? KeyRevoked;
    public event Action? SettingsChanged;
    public SettingsSnapshot Capture() { lock (_sync) return new(_revision, _effective); }
    public AppSettings Current { get { lock (_sync) return _effective; } }
    public AppSettings Desired { get { lock (_sync) return _desired; } }
    public bool RestartRequired { get { lock (_sync) return _desired.Configuration.Host != _effective.Configuration.Host; } }
    public bool CanStartListener
    {
        get
        {
            lock (_sync) return _loaded && _effective.Keys.Any(k =>
                k.Role != KeyRole.Operator && Active(k, _time.GetUtcNow()));
        }
    }
    public override string ToString() => nameof(SettingsService);

    public ApplyResult Reload()
    {
        ApplyResult result;
        ImmutableArray<KeyRevocation> notifications;
        lock (_sync)
        {
            var loaded = _store.Load();
            if (!loaded.Success) return new(false, loaded.Error);
            (result, notifications) = Activate(loaded.Settings!);
        }
        return Notify(result, notifications);
    }

    // For local settings APIs only; authorization of future UI/admin access is separate.
    public ApplyResult SaveAndApply(AppSettings settings)
    {
        ApplyResult result;
        ImmutableArray<KeyRevocation> notifications;
        lock (_sync)
        {
            var saved = _store.Save(settings);
            if (!saved.Success) return new(false, saved.Error);
            (result, notifications) = Activate(settings);
        }
        return Notify(result, notifications);
    }

    public AuthenticatedKey? Authenticate(string? presented, bool forAdministration = false)
    {
        lock (_sync)
        {
            if (!_loaded) return null;
            var now = _time.GetUtcNow();
            ApiKey? matched = null;
            // Compare every configured key. Metadata may be evaluated after the fixed-time secret comparison.
            foreach (var key in _effective.Keys)
            {
                var equal = key.Secret.Matches(presented);
                if (equal && Active(key, now) && (key.Role == KeyRole.Operator) == forAdministration)
                    matched = key;
            }
            return matched is null ? null : new(matched.KeyId, matched.ClientId, matched.Role, matched.Scopes);
        }
    }

    public static ApiKey GenerateKey(KeyRole role, string? clientId = null, ImmutableArray<KeyScope> scopes = default)
        => new()
        {
            Role = role,
            ClientId = role switch
            {
                KeyRole.SharedApplication => "shared-application",
                KeyRole.Operator => "local-operator",
                _ => clientId ?? ""
            },
            Secret = SecretValue.Generate(),
            Scopes = scopes.IsDefault
                ? (role == KeyRole.Operator ? [new("host", Operation.Admin)] : [])
                : scopes
        };

    public ApplyResult Rotate(string keyId, TimeSpan overlap, out ApiKey? replacement)
    {
        replacement = null;
        ApplyResult result;
        ImmutableArray<KeyRevocation> notifications;
        lock (_sync)
        {
            if (!_loaded || overlap < TimeSpan.Zero || overlap > TimeSpan.FromMinutes(15))
                return new(false, SettingsError.InvalidKeyOperation);
            var old = _desired.Keys.FirstOrDefault(k => k.KeyId == keyId);
            var now = _time.GetUtcNow();
            if (old is null || !Active(old, now)) return new(false, SettingsError.InvalidKeyOperation);
            var next = GenerateKey(old.Role, old.ClientId, old.Scopes) with { DisplayName = old.DisplayName };
            var expiration = now + overlap;
            if (old.ExpiresAt is { } prior && prior < expiration) expiration = prior;
            var updated = old with { ExpiresAt = expiration, Revoked = overlap == TimeSpan.Zero };
            var candidate = _desired with
            {
                Keys = _desired.Keys.Replace(old, updated).Add(next),
                Configuration = _desired.Configuration.RotateTelegramKey(keyId, next.KeyId, !updated.Revoked)
            };
            var saved = _store.Save(candidate);
            if (!saved.Success) return new(false, saved.Error);
            (result, notifications) = Activate(candidate);
            replacement = next;
        }
        return Notify(result, notifications);
    }

    public ApplyResult Revoke(string keyId)
    {
        ApplyResult result;
        ImmutableArray<KeyRevocation> notifications;
        lock (_sync)
        {
            var old = _desired.Keys.FirstOrDefault(k => k.KeyId == keyId);
            if (!_loaded || old is null) return new(false, SettingsError.InvalidKeyOperation);
            var candidate = _desired with
            {
                Keys = _desired.Keys.Replace(old, old with { Revoked = true }),
                Configuration = _desired.Configuration with { TelegramBot = _desired.Configuration.TelegramBot?.ReplaceKey(keyId, null) ?? new() }
            };
            var saved = _store.Save(candidate);
            if (!saved.Success) return new(false, saved.Error);
            (result, notifications) = Activate(candidate);
        }
        return Notify(result, notifications);
    }

    private (ApplyResult, ImmutableArray<KeyRevocation>) Activate(AppSettings candidate)
    {
        var now = _time.GetUtcNow();
        var notifications = _effective.Keys.Where(old => !old.Revoked && !candidate.Keys.Any(next =>
            next.KeyId == old.KeyId && Active(next, now) && next.Secret.Matches(old.Secret.Reveal()) &&
            next.ClientId == old.ClientId && next.Role == old.Role && next.Scopes.SequenceEqual(old.Scopes)))
            .Select(old => new KeyRevocation(old.KeyId)).ToImmutableArray();
        var activeHost = _loaded ? _effective.Configuration.Host : candidate.Configuration.Host;
        _desired = candidate;
        _effective = candidate with { Configuration = candidate.Configuration with { Host = activeHost } };
        _loaded = true;
        _revision++;
        return (new(true, SettingsError.None, candidate.Configuration.Host != activeHost), notifications);
    }

    private ApplyResult Notify(ApplyResult result, ImmutableArray<KeyRevocation> notifications)
    {
        var subscribers = KeyRevoked?.GetInvocationList() ?? [];
        bool failed = false;
        foreach (var notification in notifications)
            foreach (var subscriber in subscribers)
                try { ((Action<KeyRevocation>)subscriber)(notification); }
                catch (Exception) { failed = true; } // Observer failures cannot undo a persisted revocation or expose secrets.
        foreach (var subscriber in SettingsChanged?.GetInvocationList() ?? [])
            try { ((Action)subscriber)(); }
            catch (Exception) { failed = true; }
        return result with { NotificationFailed = failed };
    }

    private static bool Active(ApiKey key, DateTimeOffset now) => !key.Revoked &&
        (key.ExpiresAt is null || key.ExpiresAt > now);
}
