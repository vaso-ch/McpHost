using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using McpHost.Core.Settings;

namespace McpHost.Core.Diagnostics;

public sealed partial class SecretSanitizer
{
    private SecretValue[] _secrets = [];
    public void Register(IEnumerable<SecretValue> secrets) => Volatile.Write(ref _secrets, secrets.Concat(Volatile.Read(ref _secrets)).DistinctBy(s => s.Reveal(), StringComparer.Ordinal).Take(512).ToArray());
    public string Text(string text)
    {
        foreach (var secret in Volatile.Read(ref _secrets))
        {
            var value = secret.Reveal();
            if (value.Length != 0) text = text.Replace(value, "[REDACTED]", StringComparison.Ordinal);
        }
        text = BotApi().Replace(text,"/bot[REDACTED]/");
        text = Credentials().Replace(text, "$1[REDACTED]");
        text = Bearer().Replace(text, "Bearer [REDACTED]");
        text = Markers().Replace(text, "[REDACTED]");
        return Tokens().Replace(text, match => LooksLikeToken(match.Value) ? "[REDACTED]" : match.Value);
    }
    public bool ContainsKnownSecret(string text) => Volatile.Read(ref _secrets).Any(s => s.Reveal() is { Length: > 0 } value && text.Contains(value, StringComparison.Ordinal));
    public bool ContainsKnownSecret(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => ContainsKnownSecret(value.GetString()!),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsKnownSecret),
        JsonValueKind.Object => value.EnumerateObject().Any(p => ContainsKnownSecret(p.Name) || ContainsKnownSecret(p.Value)),
        _ => false
    };
    public JsonElement Json(JsonElement value)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Write(writer, value);
        return JsonSerializer.Deserialize<JsonElement>(bytes.ToArray());
    }
    private void Write(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                writer.WritePropertyName(Text(property.Name));
                if (Sensitive(property.Name)) writer.WriteStringValue("[REDACTED]"); else Write(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array) { writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) Write(writer, item); writer.WriteEndArray(); }
        else if (value.ValueKind == JsonValueKind.String) writer.WriteStringValue(Text(value.GetString()!));
        else value.WriteTo(writer);
    }
    public string Id(string? value) => value is not null && value.Length <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':') ? Text(value) : "unknown";
    public static string ExceptionSummary(Exception exception) => exception switch
    {
        OperationCanceledException => "OperationCanceledException: operation cancelled.",
        JsonException => "JsonException: invalid document.",
        HttpRequestException => "HttpRequestException: transport failed.",
        IOException => "IOException: storage or transport unavailable.",
        UnauthorizedAccessException => "UnauthorizedAccessException: access denied.",
        System.Security.Cryptography.CryptographicException => "CryptographicException: protection unavailable.",
        _ => "Exception: operation failed."
    };
    private static bool Sensitive(string name) => name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant() is
        "authorization" or "bearer" or "key" or "apikey" or "secret" or "token" or "bottoken" or "accesstoken" or "refreshtoken" or
        "apiid" or "apihash" or "session" or "sessionid" or "mcpsessionid" or "sessiondata" or "sessionmaterial" or
        "webhookurl" or "webhookkey" or "authheadervalue" or "otp" or "password" or "2fa" or "twofactorpassword" or "protectedkeys";
    private static bool LooksLikeToken(string value)
    {
        if (Guid.TryParse(value, out _)) return false; // Generated correlation/operation IDs remain usable.
        if (value.Length < 32 || value.Distinct().Count() < 12) return false;
        return (value.Any(char.IsUpper) && value.Any(char.IsLower) && value.Any(char.IsDigit)) ||
            (value.Length >= 40 && value.All(Uri.IsHexDigit));
    }
    [GeneratedRegex(@"(?i)((?:Authorization|webhook[_-]?(?:url|key|token|secret)|api[_-]?id|api[_-]?hash|api[_-]?key|bot[_-]?token|access[_-]?token|refresh[_-]?token|session(?:[_-]?(?:id|data|material))?|otp|2fa|password|secret)\s*[:=]\s*)[^\r\n,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex Credentials();
    [GeneratedRegex(@"/bot[0-9]+:[A-Za-z0-9_-]+/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BotApi();
    [GeneratedRegex(@"(?i)\bBearer\s+[^\s,"";]+", RegexOptions.CultureInvariant)] private static partial Regex Bearer();
    [GeneratedRegex(@"\bSYNTH[A-Z0-9_]+\b", RegexOptions.CultureInvariant)] private static partial Regex Markers();
    [GeneratedRegex(@"[A-Za-z0-9_+/=-]{32,}", RegexOptions.CultureInvariant)] private static partial Regex Tokens();
}
