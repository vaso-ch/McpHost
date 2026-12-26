using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace McpHost.Core.Settings;

public sealed record TelegramBotAgent
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public ImmutableArray<string> Aliases { get; init; } = [];
    public bool Enabled { get; init; } = true;
}

public sealed record TelegramBotProject
{
    public string Name { get; init; } = "";
    public ImmutableArray<string> CwdPrefixes { get; init; } = [];
    // Read legacy configuration without requiring a terminal session.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TmuxSession { get; init; }
}

public sealed record TelegramBotProfile
{
    public string Name { get; init; } = "";
    public string TokenSlot { get; init; } = "";
    public string DefaultTalkTarget { get; init; } = "";
    public string RelayAgentId { get; init; } = "";
    public string DecisionHandlerAgentId { get; init; } = "";
    public ImmutableArray<string> KeyIds { get; init; } = [];
}

public sealed record TelegramBotSettings
{
    // Null is the original single-bot format. An explicit empty list means the last bot was removed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<TelegramBotProfile>? Bots { get; init; }

    public static bool ValidSlot(string? slot) => slot is "hermes" or "grok" ||
        slot is { Length: 36 } && slot.StartsWith("bot-", StringComparison.Ordinal) &&
        Guid.TryParseExact(slot.AsSpan(4), "N", out _) && slot == slot.ToLowerInvariant();

    [JsonIgnore]
    public ImmutableArray<TelegramBotProfile> Profiles => Bots ?? [new()
    {
        Name = TokenSlot, TokenSlot = TokenSlot, DefaultTalkTarget = DefaultTalkTarget,
        RelayAgentId = RelayAgentId, DecisionHandlerAgentId = DecisionHandlerAgentId
    }];

    public string? SlotForKey(string? keyId) => Bots is not { } profiles ? TokenSlot :
        profiles.IsDefaultOrEmpty ? null : profiles.FirstOrDefault(p => p != null && !p.KeyIds.IsDefault && keyId != null && p.KeyIds.Contains(keyId))?.TokenSlot;

    internal TelegramBotSettings? ForSlot(string slot)
    {
        if (Bots is not { } profiles) return slot == TokenSlot ? this : null;
        var profile = profiles.FirstOrDefault(p => p?.TokenSlot == slot);
        return profile == null ? null : this with
        {
            Bots = null, TokenSlot = slot, DefaultTalkTarget = profile.DefaultTalkTarget,
            RelayAgentId = profile.RelayAgentId, DecisionHandlerAgentId = profile.DecisionHandlerAgentId
        };
    }

    internal TelegramBotSettings ReplaceKey(string id, string? replacement, bool overlap = false)
    {
        if (Bots is not { IsDefault: false } profiles || SlotForKey(id) == null) return this;
        return this with { Bots = profiles.Select(p => p == null || p.KeyIds.IsDefault || !p.KeyIds.Contains(id) ? p! : p with
        {
            KeyIds = replacement == null ? p.KeyIds.Remove(id) : overlap ? p.KeyIds.Add(replacement) : p.KeyIds.Replace(id, replacement)
        }).ToImmutableArray() };
    }

    public string TokenSlot { get; init; } = "hermes";
    public string WebhookSenderName { get; init; } = "";
    public ImmutableArray<long> OwnerUserIds { get; init; } = [];
    public ImmutableArray<long> GuestUserIds { get; init; } = [];
    public TelegramBotAgent? Agent(string id) => Agents.FirstOrDefault(a => a.Enabled &&
        string.Equals(id, a.Id, StringComparison.OrdinalIgnoreCase));
    public long NotifyChatId { get; init; }
    public ImmutableArray<long> CommandChatIds { get; init; } = [];
    public string DefaultTalkTarget { get; init; } = "";
    public string RelayAgentId { get; init; } = "";
    public string DecisionHandlerAgentId { get; init; } = "";
    public ImmutableArray<TelegramBotAgent> Agents { get; init; } = [];
    public ImmutableArray<TelegramBotProject> Projects { get; init; } = [];
    public int RateLimitPerMinute { get; init; } = 20;
    public int HistoryRetentionDays { get; init; } = 180;
    public int DecisionTtlHours { get; init; } = 72;

    [JsonIgnore]
    public ImmutableArray<long> EffectiveCommandChatIds => CommandChatIds.IsDefaultOrEmpty
        ? (NotifyChatId == 0 ? [] : [NotifyChatId]) : CommandChatIds;

    public TelegramBotProject? FindProjectByCwd(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || Projects.IsDefault) return null;
        var path = Normalize(cwd);
        // Prefer the most specific configured directory; never match a sibling directory.
        return Projects.Where(p => p is not null && !p.CwdPrefixes.IsDefault)
            .SelectMany(p => p.CwdPrefixes.Where(prefix => !string.IsNullOrWhiteSpace(prefix))
                .Select(prefix => (Project: p, Prefix: Normalize(prefix))))
            .Where(p => path.Equals(p.Prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(p.Prefix + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Prefix.Length).Select(p => p.Project).FirstOrDefault();
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
}
