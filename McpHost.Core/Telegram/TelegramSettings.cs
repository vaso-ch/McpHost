using System.Text.Json.Serialization;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

// Local application settings only. Never part of MCP contracts or bindable views.
public sealed class TelegramSettings
{
    public bool RestoreOnStartup { get; init; }
    [JsonIgnore] public int ApiId { get; init; }
    [JsonIgnore] public SecretValue ApiHash { get; init; } = SecretValue.Empty;
    [JsonIgnore] public SecretValue Phone { get; init; } = SecretValue.Empty;
    public bool IsValid => ApiId > 0 && ApiHash.Reveal() is { Length: 32 } hash && hash.All(Uri.IsHexDigit)
        && Phone.Reveal() is { Length: >= 5 and <= 32 } phone && phone[0] == '+' && phone[1..].All(char.IsAsciiDigit);
    public override string ToString() => "TelegramSettings [REDACTED]";
}

public enum TelegramError { None, NotConfigured, StorageUnavailable, Reconfigure, LoginFailed, Cancelled, SessionRevoked, Busy, FloodWait, Timeout }
public sealed record TelegramStatus(string State, TelegramError Error = TelegramError.None)
{
    public TelegramGateStatus Gate { get; init; } = new(0, TelegramApiError.None);
}
public sealed record TelegramUserProfile(long Id, string? Username, string? FirstName, string? LastName, bool IsBot, bool IsPremium);
public enum TelegramPrompt { VerificationCode, Password, Email, EmailCode }

public interface ITelegramLoginPrompt
{
    Task<string> RequestAsync(TelegramPrompt prompt, CancellationToken cancellationToken);
}
