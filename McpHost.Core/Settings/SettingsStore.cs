using McpHost.Core.Diagnostics;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpHost.Core.Settings;

public sealed class SettingsStore
{
    private const int MaxDocumentBytes = 1024 * 1024;
    private readonly string? _directory;
    private readonly ISecretProtector _protector;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    // Override is a directory, not a secret-bearing command-line argument.
    public SettingsStore(string? directory = null, ISecretProtector? protector = null)
    {
        _protector = protector ?? new CurrentUserDpapiProtector();
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (directory is null && string.IsNullOrEmpty(local)) return;
            var full = Path.GetFullPath(directory ?? Path.Combine(local, "McpHost"));
            if (full != Path.GetPathRoot(full)) _directory = full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
    }

    private DiagnosticsHub? _diagnostics;
    public DiagnosticsHub Diagnostics => LazyInitializer.EnsureInitialized(ref _diagnostics, () => new DiagnosticsHub(_directory));
    public string? DirectoryPath => _directory;

    public override string ToString() => nameof(SettingsStore);

    public SettingsResult Load()
    {
        if (_directory is null) return Failure(SettingsError.StorageUnavailable);
        try
        {
            using var gate = OpenStore();
            var path = Path.Combine(_directory, "settings.json");
            StorePermissions.ProtectFile(path);
            if (!File.Exists(path)) return new(true, SettingsError.None, new AppSettings());
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxDocumentBytes) return Failure(SettingsError.InvalidConfiguration);
            var bytes = new byte[(int)file.Length];
            try
            {
                file.ReadExactly(bytes);
                using var parsed = JsonDocument.Parse(bytes);
                RejectDuplicateProperties(parsed.RootElement);
                var document = JsonSerializer.Deserialize<StoredDocument>(bytes, Json);
                if (document is null) return Failure(SettingsError.InvalidConfiguration);
                if (document.Version != 1) return Failure(SettingsError.UnsupportedVersion);
                ImmutableArray<StoredKey> keys;
                if (document.Protection == SecretProtection.DpapiCurrentUser)
                {
                    if (document.Keys is not null || string.IsNullOrEmpty(document.ProtectedKeys))
                        return Failure(SettingsError.InvalidConfiguration);
                    byte[]? plaintext = null;
                    try
                    {
                        plaintext = _protector.Unprotect(Convert.FromBase64String(document.ProtectedKeys));
                        using var keyJson = JsonDocument.Parse(plaintext);
                        RejectDuplicateProperties(keyJson.RootElement);
                        keys = JsonSerializer.Deserialize<ImmutableArray<StoredKey>>(plaintext, Json);
                    }
                    catch (Exception)
                    {
                        // No raw cryptographic or JSON exception (or inner exception) crosses this boundary.
                        return Failure(SettingsError.DecryptionFailedReconfigure);
                    }
                    finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
                }
                else if (document.Protection == SecretProtection.None)
                {
                    if (document.ProtectedKeys is not null) return Failure(SettingsError.InvalidConfiguration);
                    keys = document.Keys ?? [];
                }
                else return Failure(SettingsError.InvalidConfiguration);
                if (keys.IsDefault || keys.Any(k => k is null)) return Failure(SettingsError.InvalidConfiguration);
                var settings = new AppSettings
                {
                    Version = document.Version, Protection = document.Protection,
                    Configuration = document.Configuration,
                    Keys = keys.Select(k => new ApiKey
                    {
                        KeyId = k.KeyId, ClientId = k.ClientId, DisplayName = k.DisplayName, Role = k.Role, Scopes = k.Scopes,
                        Secret = SecretValue.FromValue(k.Secret), ExpiresAt = k.ExpiresAt, Revoked = k.Revoked
                    }).ToImmutableArray()
                };
                Diagnostics.Sanitizer.Register(settings.Keys.Select(k => k.Secret));
                // A malformed bot policy disables that module, not the entire host.
                // Save still performs full validation before accepting edits.
                var error = SettingsValidation.Validate(settings, validateTelegramBot: false);
                return error == SettingsError.None ? new(true, error, settings) : Failure(error);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (JsonException) { return Failure(SettingsError.InvalidConfiguration); }
        catch (Exception) { return Failure(SettingsError.StorageUnavailable); }
    }

    public SettingsResult Save(AppSettings settings)
    {
        var error = SettingsValidation.Validate(settings);
        if (error != SettingsError.None) return Failure(error);
        try
        {
            var deliverySecrets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var receiver in settings.Configuration.TelegramWatchReceivers)
                if (!receiver.IsGrok && !deliverySecrets.Add(receiver.OpenSecret(settings.Keys, _protector).Reveal()))
                    return Failure(SettingsError.InvalidConfiguration);
        }
        catch (Exception) { return Failure(SettingsError.ProtectionUnavailable); }
        Diagnostics.Sanitizer.Register(settings.Keys.Select(k => k.Secret));
        if (_directory is null) return Failure(SettingsError.StorageUnavailable);
        byte[]? encoded = null;
        try
        {
            var keys = settings.Keys.Select(k => new StoredKey
            {
                KeyId = k.KeyId, ClientId = k.ClientId, DisplayName = k.DisplayName, Role = k.Role, Scopes = k.Scopes,
                Secret = k.Secret.Reveal(), ExpiresAt = k.ExpiresAt, Revoked = k.Revoked
            }).ToImmutableArray();
            var document = new StoredDocument
            {
                Version = 1, Protection = settings.Protection, Configuration = settings.Configuration
            };
            if (settings.Protection == SecretProtection.DpapiCurrentUser)
            {
                var plaintext = JsonSerializer.SerializeToUtf8Bytes(keys, Json);
                try { document.ProtectedKeys = Convert.ToBase64String(_protector.Protect(plaintext)); }
                catch (Exception) { return Failure(SettingsError.ProtectionUnavailable); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            else document.Keys = keys;
            encoded = JsonSerializer.SerializeToUtf8Bytes(document, Json);
            if (encoded.Length > MaxDocumentBytes) return Failure(SettingsError.InvalidConfiguration);
            using var gate = OpenStore();
            var path = Path.Combine(_directory, "settings.json");
            StorePermissions.ProtectFile(path);
            if (settings.Protection == SecretProtection.DpapiCurrentUser)
            {
                // Only ciphertext, never plaintext credentials, is written to this staging file.
                var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".protected.tmp");
                try
                {
                    WriteFile(temporary, encoded, FileMode.CreateNew);
                    File.Move(temporary, path, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            else
            {
                // Plaintext mode writes only the final ACL-protected app settings file.
                // There is deliberately no plaintext backup or temporary copy on disk.
                WriteFile(path, encoded, FileMode.Create);
            }
            return new(true, SettingsError.None, settings);
        }
        catch (Exception) { return Failure(SettingsError.StorageUnavailable); }
        finally { if (encoded is not null) CryptographicOperations.ZeroMemory(encoded); }
    }

    private FileStream OpenStore()
    {
        StorePermissions.PrepareDirectory(_directory!);
        var path = Path.Combine(_directory!, "settings.lock");
        StorePermissions.ProtectFile(path);
        var gate = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return gate;
    }

    private static void WriteFile(string path, byte[] bytes, FileMode mode)
    {
        using var file = new FileStream(path, mode, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        // New files inherit the already-restricted directory ACL.
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate settings property.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }

    private SettingsResult Failure(SettingsError error)
    { Diagnostics.Log(DiagnosticCode.SettingsFailure, settingsError: error); return new(false, error); }

    private sealed class StoredDocument
    {
        [JsonRequired] public int Version { get; set; }
        public SecretProtection Protection { get; set; }
        public AppConfiguration Configuration { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ImmutableArray<StoredKey>? Keys { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ProtectedKeys { get; set; }
        public override string ToString() => "StoredDocument [REDACTED]";
    }

    private sealed class StoredKey
    {
        [JsonRequired] public string KeyId { get; set; } = "";
        [JsonRequired] public string ClientId { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DisplayName { get; set; }
        [JsonRequired] public KeyRole Role { get; set; }
        public ImmutableArray<KeyScope> Scopes { get; set; } = [];
        [JsonRequired] public string Secret { get; set; } = "";
        public DateTimeOffset? ExpiresAt { get; set; }
        public bool Revoked { get; set; }
        public override string ToString() => "StoredKey [REDACTED]";
    }
}
