using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpHost.Core.Settings;

[JsonConverter(typeof(RedactedSecretConverter))]
public sealed class SecretValue
{
    private readonly string _value;
    private SecretValue(string value) => _value = value;
    public static SecretValue Empty { get; } = new("");
    public static SecretValue FromValue(string value) => new(value ?? "");
    public static SecretValue Generate() => new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    // Explicit reveal is for local settings UI provisioning only. Never log the return value.
    public string Reveal() => _value;
    public override string ToString() => "[REDACTED]";

    public bool Matches(string? presented)
    {
        if (string.IsNullOrEmpty(presented) || presented.Length > 4096 || _value.Length == 0) return false;
        byte[] expectedBytes = Encoding.UTF8.GetBytes(_value);
        byte[] presentedBytes = Encoding.UTF8.GetBytes(presented);
        Span<byte> expectedHash = stackalloc byte[32];
        Span<byte> presentedHash = stackalloc byte[32];
        try
        {
            SHA256.HashData(expectedBytes, expectedHash);
            SHA256.HashData(presentedBytes, presentedHash);
            return CryptographicOperations.FixedTimeEquals(expectedHash, presentedHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedBytes);
            CryptographicOperations.ZeroMemory(presentedBytes);
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(presentedHash);
        }
    }
}

public sealed class RedactedSecretConverter : JsonConverter<SecretValue>
{
    public override SecretValue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        => throw new JsonException("Use the app settings store to load secret material.");
    public override void Write(Utf8JsonWriter writer, SecretValue value, JsonSerializerOptions options)
        => writer.WriteStringValue("[REDACTED]");
}
