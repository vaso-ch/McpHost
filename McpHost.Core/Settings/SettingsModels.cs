using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace McpHost.Core.Settings;

public enum SecretProtection { None, DpapiCurrentUser }
public enum KeyRole { SharedApplication, Operator, Client }
public enum Operation { Read, Write, Admin }
public enum SettingsError
{
    None, InvalidConfiguration, UnsupportedVersion, StorageUnavailable,
    DecryptionFailedReconfigure, ProtectionUnavailable, InvalidKeyOperation
}

public sealed record HostSettings
{
    public string Bind { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 17841;
    public string Path { get; init; } = "/mcp";
    public override string ToString() => nameof(HostSettings);
}

public sealed record ModuleFlags
{
    public bool Demo { get; init; }
    public bool TelegramUser { get; init; }
    public bool TelegramBot { get; init; }
    public bool ElementUser { get; init; }
    public bool Office { get; init; }
    public bool Excel { get; init; }
    public bool Word { get; init; }
    public bool Video { get; init; }
    public bool Playwright { get; init; }
    public bool WriteEnabled { get; init; }
}

public sealed record RuntimeLimits
{
    public int DeadlineSeconds { get; init; } = 30;
    public int Parallelism { get; init; } = 8;
    public int QueueCapacity { get; init; } = 100;
    public int PageSize { get; init; } = 50;
    public int MaxPageSize { get; init; } = 100;
    public int MaxMessageBytes { get; init; } = 1024 * 1024;
}

public sealed record SecurityPolicy
{
    public ImmutableArray<string> AllowedOrigins { get; init; } = [];
    public bool AllowsOrigin(string? origin) => origin is null || AllowedOrigins.Contains(origin, StringComparer.Ordinal);
    public override string ToString() => nameof(SecurityPolicy);
}

public sealed record TelegramPeerAllowEntry(string PeerType, long PeerId);
public sealed record ElementRoomAllowEntry(string RoomId);

public sealed record ToolStorageSettings
{
    // Empty uses a private tool-storage directory beside this installation's settings.
    public string RootPath { get; init; } = "";
}
public sealed record TelegramMediaSettings
{
    public long MaxDownloadBytes { get; init; } = 20L * 1024 * 1024;
}

public sealed record AppConfiguration
{
    public HostSettings Host { get; init; } = new();
    public ModuleFlags Modules { get; init; } = new();
    public VideoSettings Video { get; init; } = new();
    public RuntimeLimits Runtime { get; init; } = new();
    public SecurityPolicy Security { get; init; } = new();
    public ToolStorageSettings Storage { get; init; } = new();
    public TelegramMediaSettings TelegramMedia { get; init; } = new();
    public TelegramBotSettings TelegramBot { get; init; } = new();
    public ImmutableArray<TelegramPeerAllowEntry> TelegramReadAllowlist { get; init; } = [];
    public ImmutableArray<TelegramPeerAllowEntry> TelegramWriteAllowlist { get; init; } = [];
    public ImmutableArray<string> TelegramDialogCatalogClients { get; init; } = [];
    public ImmutableArray<string> TelegramDialogCatalogKeyIds { get; init; } = [];
    public ImmutableArray<TelegramWatchReceiver> TelegramWatchReceivers { get; init; } = [];
    public TelegramWatchCircles TelegramWatchCircles { get; init; } = new();
    public ImmutableArray<ElementRoomAllowEntry> ElementReadAllowlist { get; init; } = [];
    public ImmutableArray<ElementRoomAllowEntry> ElementWriteAllowlist { get; init; } = [];
    public string ElementIdentity { get; init; } = "";
    public TelegramWatchReceiver? WatchReceiver(string clientId, string? keyId) =>
        TelegramWatchReceivers.FirstOrDefault(receiver => receiver.Matches(clientId, keyId));

    internal AppConfiguration RotateTelegramKey(string id, string next, bool overlap = false)
    {
        ImmutableArray<string> Replace(ImmutableArray<string> ids) => !ids.Contains(id) ? ids :
            overlap ? ids.Add(next) : ids.Replace(id, next);
        return this with
        {
            TelegramBot = TelegramBot?.ReplaceKey(id, next, overlap) ?? new(),
            TelegramDialogCatalogKeyIds = Replace(TelegramDialogCatalogKeyIds),
            TelegramWatchReceivers = [.. TelegramWatchReceivers.Select(r => r.KeyIds is { } ids && ids.Contains(id)
                ? r with { KeyIds = Replace(ids) } : r)]
        };
    }
    public override string ToString() => nameof(AppConfiguration);
}

public sealed record KeyScope(string ModuleId, Operation Operation)
{
    public override string ToString() => nameof(KeyScope);
}

public sealed record ApiKey
{
    public string KeyId { get; init; } = Guid.NewGuid().ToString("N");
    // Local UI label. It is not part of the authenticated identity or the runner session stamp.
    [JsonIgnore] public string? DisplayName { get; init; }
    public string ClientId { get; init; } = "";
    public KeyRole Role { get; init; }
    public ImmutableArray<KeyScope> Scopes { get; init; } = [];
    [JsonIgnore] public SecretValue Secret { get; init; } = SecretValue.Empty;
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool Revoked { get; init; }
    public override string ToString() => "ApiKey [REDACTED]";
}

public sealed record AppSettings
{
    public int Version { get; init; } = 1;
    public SecretProtection Protection { get; init; }
    public AppConfiguration Configuration { get; init; } = new();
    [JsonIgnore] public ImmutableArray<ApiKey> Keys { get; init; } = [];
    public override string ToString() => "AppSettings [REDACTED]";
}

public sealed record SettingsResult(bool Success, SettingsError Error, AppSettings? Settings = null)
{
    public override string ToString() => Success ? "Settings: OK" : $"Settings: {Error}";
}

public sealed record ApplyResult(bool Success, SettingsError Error, bool RestartRequired = false, bool NotificationFailed = false)
{
    public override string ToString() => Success ? "Settings applied" : $"Settings: {Error}";
}

public sealed record AuthenticatedKey(string KeyId, string ClientId, KeyRole Role, ImmutableArray<KeyScope> Scopes)
{
    public override string ToString() => "AuthenticatedKey [REDACTED]";
}

// A future session manager subscribes using key identity, never the secret value.
public sealed record KeyRevocation(string KeyId)
{
    public override string ToString() => nameof(KeyRevocation);
}

public sealed record SettingsSnapshot(long Revision, AppSettings Settings)
{
    public override string ToString() => nameof(SettingsSnapshot);
}
