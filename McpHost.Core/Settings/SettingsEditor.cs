using System.Collections.Immutable;
namespace McpHost.Core.Settings;

public sealed record KeySummary(string KeyId, string ClientId, KeyRole Role, string Scopes, string State)
{
    public string? DisplayName { get; init; }
    public string Name => DisplayName ?? ClientId;
    public string ShortId => KeyId[^Math.Min(8, KeyId.Length)..];
    public string MaskedSecret => "••••••••";
    public override string ToString() => nameof(KeySummary);
}

// UI-independent edit buffer. No credential is exposed as a bindable property.
public sealed class SettingsEditor(SettingsService service)
{
    private AppSettings _draft = service.Desired;
    public AppConfiguration Configuration { get; set; } = service.Desired.Configuration;
    public SecretProtection Protection { get; set; } = service.Desired.Protection;
    public bool FutureModulesAvailable => false;
    public bool TelegramLoginAvailable => true;
    public string IntegrationNotice => "Telegram local login is available in the session window. Enable telegram_user, grant a read scope, and select peers in the read allowlist. A Hermes bot token can be saved separately; telegram_bot:read grants identity and status tools.";
    public bool CanStartListener => service.CanStartListener;
    public bool RestartRequired => service.RestartRequired;
    public ImmutableArray<string> TelegramCatalogReaders => _draft.Keys
        .Where(key => key.Role == KeyRole.Client && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "telegram_user" && scope.Operation == Operation.Read))
        .Select(key => key.ClientId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
    public string? TelegramBotValidationError => SettingsValidation.TelegramBotError(Configuration.TelegramBot, Configuration.Modules.TelegramBot);
    public ImmutableArray<KeySummary> Keys => _draft.Keys.Select(key => new KeySummary(key.KeyId, key.ClientId, key.Role,
        string.Join(Environment.NewLine, key.Scopes.Select(scope => scope.ModuleId + ":" + scope.Operation.ToString().ToLowerInvariant())),
        key.Revoked ? "revoked" : key.ExpiresAt <= DateTimeOffset.UtcNow ? "expired" : "active") { DisplayName = key.DisplayName }).ToImmutableArray();
    public override string ToString() => nameof(SettingsEditor);

    public bool AddKey(KeyRole role, string clientId, string scopes, SecretValue? imported = null)
    {
        if (!TryScopes(role, scopes, out var parsed)) return false;
        var key = SettingsService.GenerateKey(role, clientId, parsed);
        if (imported is not null) key = key with { Secret = imported };
        if (!SetKeys(_draft.Keys.Add(key))) return false;
        if (key.Role == KeyRole.Client && key.Scopes.Contains(UserRead)) SeparateNewReader(key);
        return true;
    }
    // Provision on enable only. Saving other settings must not undo an explicit deletion.
    public bool EnsureNewModuleProfiles()
    {
        var old = _draft.Configuration.Modules;
        var next = Configuration.Modules;
        return (!next.Demo || old.Demo || EnsureDemoRunnerProfile(out _)) &&
            (!next.TelegramBot || old.TelegramBot || EnsureTelegramBotRunnerProfile(out _)) &&
            (!next.TelegramUser || old.TelegramUser || EnsureTelegramUserRunnerProfile(out _)) &&
            (!next.ElementUser || old.ElementUser || EnsureElementUserRunnerProfile(out _)) &&
            (!next.Office || old.Office || EnsureOutlookRunnerProfile(out _)) &&
            (!next.Excel || old.Excel || EnsureExcelRunnerProfile(out _)) &&
            (!next.Video || old.Video || EnsureVideoRunnerProfile(out _)) &&
            (!next.Word || old.Word || EnsureWordRunnerProfile(out _));
    }

    public bool EnsureDemoRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "demo" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-demo", "demo:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureTelegramBotRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "telegram_bot" && scope.Operation == Operation.Read)))
            return true;
        var policy = Configuration.TelegramBot;
        if (policy?.Bots is { } profiles)
        {
            if (profiles.IsDefaultOrEmpty || profiles.Any(p => p is null || p.KeyIds.IsDefault)) return false;
            var original = _draft;
            var linked = profiles.ToBuilder();
            for (int i = 0; i < profiles.Length; i++)
            {
                var client = i == 0 ? "local-telegram-bot" : $"local-telegram-bot-{i + 1}";
                if (!AddKey(KeyRole.Client, client, "telegram_bot:read")) { _draft = original; return false; }
                linked[i] = profiles[i] with { KeyIds = profiles[i].KeyIds.Add(_draft.Keys[^1].KeyId) };
            }
            Configuration = Configuration with { TelegramBot = policy with { Bots = linked.ToImmutable() } };
        }
        else if (!AddKey(KeyRole.Client, "local-telegram-bot", "telegram_bot:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureTelegramUserRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "telegram_user" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-telegram-user", "telegram_user:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureElementUserRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "element_user" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-element-user", "element_user:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureOutlookRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "outlook" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-outlook", "outlook:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureExcelRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "excel" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-excel", "excel:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureVideoRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Contains(new KeyScope("video", Operation.Read)))) return true;
        if (!AddKey(KeyRole.Client, "local-video", "video:read")) return false;
        created = true;
        return true;
    }
    public bool EnsureWordRunnerProfile(out bool created)
    {
        created = false;
        if (_draft.Keys.Any(key => key.Role != KeyRole.Operator && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow) &&
            key.Scopes.Any(scope => scope.ModuleId == "word" && scope.Operation == Operation.Read)))
            return true;
        if (!AddKey(KeyRole.Client, "local-word", "word:read")) return false;
        created = true;
        return true;
    }
    public bool RenameConnection(string keyId, string? name)
    {
        var key = _draft.Keys.FirstOrDefault(k => k.KeyId == keyId);
        if (key is null || key.Role == KeyRole.Operator) return false;
        var label = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        return SetKeys(_draft.Keys.Replace(key, key with { DisplayName = label }));
    }

    public bool DeleteConnection(string keyId)
    {
        var key = _draft.Keys.FirstOrDefault(k => k.KeyId == keyId);
        if (key is null || key.Role == KeyRole.Operator || !SetKeys(_draft.Keys.Remove(key))) return false;
        UpdateBotKey(keyId, null);
        return true;
    }

    private ApiKey? ActiveClient(string id) => _draft.Keys.FirstOrDefault(k =>
        k.KeyId == id && k.Role == KeyRole.Client && !k.Revoked && (k.ExpiresAt == null || k.ExpiresAt > DateTimeOffset.UtcNow));

    private static readonly KeyScope UserRead = new("telegram_user", Operation.Read);

    public bool SetTelegramRead(string keyId, bool enabled)
    {
        if (ActiveClient(keyId) is not { } key) return false;
        if (key.Scopes.Contains(UserRead) == enabled) return true;
        var scopes = enabled ? key.Scopes.Add(UserRead) : key.Scopes.RemoveAll(s => s == UserRead);
        if (!SetKeys(_draft.Keys.Replace(key, key with { Scopes = scopes }))) return false;
        if (enabled) SeparateNewReader(key);
        return true;
    }

    private ImmutableArray<string> ClientReaders(string clientId) => [.. _draft.Keys
        .Where(k => k.Role == KeyRole.Client && k.ClientId == clientId && !k.Revoked && k.Scopes.Contains(UserRead) &&
            (k.ExpiresAt is null || k.ExpiresAt > DateTimeOffset.UtcNow)).Select(k => k.KeyId)];

    // Adding a reader to a client that already has readers must not copy their catalog or text consent.
    private void SeparateNewReader(ApiKey reader)
    {
        var saved = service.Desired;
        if (saved.Keys.Any(k => k.KeyId == reader.KeyId && k.Scopes.Contains(UserRead))) return;
        // A client-wide policy being provisioned together with its initial keys is intentional.
        // Only migrate inherited grants from the previously saved configuration.
        var current = saved.Configuration;
        var existing = ClientReaders(reader.ClientId).Remove(reader.KeyId);
        if (existing.IsEmpty) return;
        var client = reader.ClientId;
        if (current.TelegramDialogCatalogClients.Contains(client) && Configuration.TelegramDialogCatalogClients.Contains(client))
            Configuration = Configuration with
            {
                TelegramDialogCatalogClients = Configuration.TelegramDialogCatalogClients.Remove(client),
                TelegramDialogCatalogKeyIds = [.. Configuration.TelegramDialogCatalogKeyIds.Union(existing)]
            };
        if (current.WatchReceiver(client, reader.KeyId) is { KeyIds: null } &&
            Configuration.WatchReceiver(client, reader.KeyId) is { KeyIds: null } shared)
            Configuration = Configuration with
            {
                TelegramWatchReceivers = Configuration.TelegramWatchReceivers.Replace(shared, shared with { KeyIds = existing })
            };
    }

    public bool SetTelegramCatalog(string keyId, bool enabled)
    {
        if (ActiveClient(keyId) is not { } key || enabled && !key.Scopes.Contains(UserRead)) return false;
        var clients = Configuration.TelegramDialogCatalogClients;
        var ids = Configuration.TelegramDialogCatalogKeyIds.ToHashSet(StringComparer.Ordinal);
        // Expand a shared legacy grant only when editing that client's catalog access.
        if (clients.Contains(key.ClientId)) ids.UnionWith(ClientReaders(key.ClientId));
        if (enabled) ids.Add(keyId); else ids.Remove(keyId);
        Configuration = Configuration with
        {
            TelegramDialogCatalogClients = clients.Remove(key.ClientId),
            TelegramDialogCatalogKeyIds = [.. ids.Order(StringComparer.Ordinal)]
        };
        return true;
    }

    public bool SetTelegramReceiver(string keyId, TelegramWatchReceiver? receiver)
    {
        if (ActiveClient(keyId) is not { } key || receiver != null && receiver.ClientId != key.ClientId) return false;
        var old = Configuration.WatchReceiver(key.ClientId, keyId);
        if (receiver != null && !key.Scopes.Contains(UserRead) && old == null) return false;
        var all = Configuration.TelegramWatchReceivers;
        if (old != null)
        {
            // Renaming a shared local endpoint must not duplicate its protected credential.
            if (!old.IsGrok && receiver != null && receiver with { DisplayName = old.DisplayName } == old)
            {
                Configuration = Configuration with { TelegramWatchReceivers = all.Replace(old, receiver) };
                return true;
            }
            var remaining = (old.KeyIds ?? ClientReaders(key.ClientId)).Remove(keyId);
            all = remaining.IsEmpty ? all.Remove(old) : all.Replace(old, old with { KeyIds = remaining });
        }
        if (receiver != null)
        {
            if (!receiver.IsGrok && all.Any(r => !r.IsGrok && r.ClientId == key.ClientId && r.AgentId == receiver.AgentId))
                return false;
            all = all.Add(receiver with { KeyIds = [keyId] });
        }
        Configuration = Configuration with { TelegramWatchReceivers = all };
        return true;
    }

    public bool SetScopes(string keyId, string scopes)
    {
        var key = _draft.Keys.FirstOrDefault(key => key.KeyId == keyId);
        if (key is null || key.Role == KeyRole.Operator || !TryScopes(key.Role, scopes, out var parsed)) return false;
        if (!SetKeys(_draft.Keys.Replace(key, key with { Scopes = parsed }))) return false;
        if (key.Role == KeyRole.Client && parsed.Contains(UserRead) && !key.Scopes.Contains(UserRead)) SeparateNewReader(key);
        if (!parsed.Any(scope => scope.ModuleId == "telegram_bot")) UpdateBotKey(keyId, null);
        return true;
    }
    public bool Revoke(string keyId)
    {
        var key = _draft.Keys.FirstOrDefault(key => key.KeyId == keyId);
        if (key is null || !SetKeys(_draft.Keys.Replace(key, key with { Revoked = true }))) return false;
        UpdateBotKey(keyId, null);
        return true;
    }
    public bool Rotate(string keyId)
    {
        var key = _draft.Keys.FirstOrDefault(key => key.KeyId == keyId);
        if (key is null || key.Revoked || !SetKeys(_draft.Keys.Replace(key, key with { Revoked = true })
            .Add(SettingsService.GenerateKey(key.Role, key.ClientId, key.Scopes) with { DisplayName = key.DisplayName }))) return false;
        Configuration = Configuration.RotateTelegramKey(keyId, _draft.Keys[^1].KeyId);
        return true;
    }
    private void UpdateBotKey(string keyId, string? replacement)
    {
        if (Configuration.TelegramBot is { } policy)
            Configuration = Configuration with { TelegramBot = policy.ReplaceKey(keyId, replacement) };
    }
    public ApplyResult Save()
    {
        var normalized = Configuration with
        {
            TelegramReadAllowlist = TelegramReadAllowlist.Normalize(Configuration.TelegramReadAllowlist),
            TelegramWriteAllowlist = TelegramReadAllowlist.Normalize(Configuration.TelegramWriteAllowlist)
        };
        var candidate = _draft with { Configuration = normalized, Protection = Protection };
        var error = SettingsValidation.Validate(candidate);
        if (error != SettingsError.None) return new(false, error);
        var result = service.SaveAndApply(candidate);
        if (result.Success) { _draft = service.Desired; Configuration = _draft.Configuration; }
        return result;
    }
    public void Reset()
    {
        _draft = service.Desired;
        Configuration = _draft.Configuration;
        Protection = _draft.Protection;
    }
    private bool SetKeys(ImmutableArray<ApiKey> keys)
    {
        var candidate = _draft with { Keys = keys };
        // Key staging must remain available while repairing an invalid bot policy.
        // Save validates the completed bot policy along with all other settings.
        if (SettingsValidation.Validate(candidate, validateTelegramBot: false) != SettingsError.None) return false;
        _draft = candidate;
        return true;
    }
    private static bool TryScopes(KeyRole role, string text, out ImmutableArray<KeyScope> scopes)
    {
        scopes = [];
        if (role == KeyRole.Operator) { scopes = [new("host", Operation.Admin)]; return true; }
        var list = ImmutableArray.CreateBuilder<KeyScope>();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(':');
            if (parts.Length != 2 || !Enum.TryParse<Operation>(parts[1], true, out var operation) || operation == Operation.Admin) return false;
            list.Add(new(parts[0], operation));
        }
        scopes = list.ToImmutable();
        return true;
    }
    public static string ErrorMessage(SettingsError error) => error switch
    {
        SettingsError.ProtectionUnavailable => "Windows protection is unavailable. Settings were not saved.",
        SettingsError.DecryptionFailedReconfigure => "Windows could not decrypt these settings. Reconfiguration is required.",
        SettingsError.StorageUnavailable => "Settings storage is unavailable. Retry after closing other settings editors.",
        _ => "Settings are invalid. Check the port, limits, origins, Telegram peer allowlists and key scopes."
    };
}
