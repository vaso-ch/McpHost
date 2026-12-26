using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace McpHost.Core.Settings;

public sealed record TelegramWatchReceiver(string ClientId, string AgentId, int Port = 0, string CertificateSha256 = "",
    string ProtectedSecret = "")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGrok => Port == 0;
    // Legacy routes cover a client. Explicit bindings limit delivery to the selected key IDs.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? KeyIds { get; init; }
    public bool Matches(string clientId, string? keyId) => ClientId == clientId &&
        (KeyIds is null || keyId != null && KeyIds.Value.Contains(keyId));
    public bool IncludeText { get; init; }
    // Local caption only. Never used for authorization, routing or receiver revision.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
    public override string ToString() => IsGrok ? $"{ClientId} → {AgentId} · Grok HTTPS" : $"{ClientId} → {AgentId} · 127.0.0.1:{Port}";

    internal bool ValidTransport(int hostPort) => IsGrok
        ? CertificateSha256 == "" && ProtectedSecret == ""
        : !IncludeText && Port is > 0 and <= 65535 && Port != hostPort &&
            CertificateSha256 is { Length: 64 } && CertificateSha256.All(Uri.IsHexDigit) &&
            !string.IsNullOrWhiteSpace(ProtectedSecret);

    public static TelegramWatchReceiver Create(string clientId, string agentId, int port, string pin, string secret,
        ISecretProtector? protector = null)
    {
        if (!Valid(secret)) throw new ArgumentException("Use a separate 32–256 character bearer token.");
        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            return new(clientId, agentId, port, pin.ToUpperInvariant(),
                Convert.ToBase64String((protector ?? new CurrentUserDpapiProtector()).Protect(bytes)));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public SecretValue OpenSecret(IEnumerable<ApiKey> keys, ISecretProtector? protector = null)
    {
        var bytes = (protector ?? new CurrentUserDpapiProtector()).Unprotect(Convert.FromBase64String(ProtectedSecret));
        try
        {
            var value = Encoding.UTF8.GetString(bytes);
            if (!Valid(value) || keys.Any(key => key.Secret.Matches(value)))
                throw new CryptographicException("Invalid delivery credential.");
            return SecretValue.FromValue(value);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool Valid(string value) => value.Length is >= 32 and <= 256 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+' or '/' or '=');

    internal string Revision => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{Port}:{CertificateSha256}:{ProtectedSecret}")));
}
