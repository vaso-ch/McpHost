using System.Text.RegularExpressions;

namespace McpHost.Core.Settings;

public static partial class SettingsValidation
{
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    public static SettingsError Validate(AppSettings? settings, bool validateTelegramBot = true)
    {
        if (settings is null) return SettingsError.InvalidConfiguration;
        if (settings.Version != 1) return SettingsError.UnsupportedVersion;
        if (!Enum.IsDefined(settings.Protection) || settings.Configuration is not { } c ||
            c.Host is null || c.Modules is null || c.Runtime is null || c.Security is null || c.Video is not { Valid: true } ||
            c.Host.Bind != "127.0.0.1" || c.Host.Port is < 1 or > 65535 || c.Host.Path != "/mcp" ||
            c.Storage is null || !ValidStorageRoot(c.Storage.RootPath) ||
            c.TelegramMedia is null || c.TelegramMedia.MaxDownloadBytes is < 1 or > 2147483648L ||
            c.Security.AllowedOrigins.IsDefault || settings.Keys.IsDefault || settings.Keys.Length > 256)
            return SettingsError.InvalidConfiguration;
        var r = c.Runtime;
        if (r.DeadlineSeconds is < 1 or > 3600 || r.Parallelism is < 1 or > 128 ||
            r.QueueCapacity is < 1 or > 10000 || r.PageSize < 1 || r.PageSize > r.MaxPageSize ||
            r.MaxPageSize is < 1 or > 100 || r.MaxMessageBytes is < 256 or > 1048576)
            return SettingsError.InvalidConfiguration;
        if (c.Security.AllowedOrigins.Length > 100 || c.Security.AllowedOrigins.Any(o => !ValidOrigin(o)))
            return SettingsError.InvalidConfiguration;
        if (!ValidPeers(c.TelegramReadAllowlist) || !ValidPeers(c.TelegramWriteAllowlist))
            return SettingsError.InvalidConfiguration;
        if (c.TelegramDialogCatalogClients.IsDefault || c.TelegramDialogCatalogClients.Length > 256 ||
            c.TelegramDialogCatalogClients.Any(id => !ValidId(id) || id is "shared-application" or "local-operator") ||
            c.TelegramDialogCatalogClients.Distinct(StringComparer.Ordinal).Count() != c.TelegramDialogCatalogClients.Length)
            return SettingsError.InvalidConfiguration;
        if (c.TelegramDialogCatalogKeyIds.IsDefault || c.TelegramDialogCatalogKeyIds.Length > 256 ||
            c.TelegramDialogCatalogKeyIds.Any(id => !ValidId(id)) ||
            c.TelegramDialogCatalogKeyIds.Distinct(StringComparer.Ordinal).Count() != c.TelegramDialogCatalogKeyIds.Length)
            return SettingsError.InvalidConfiguration;
        var watchedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (c.TelegramWatchReceivers.IsDefault || c.TelegramWatchReceivers.Length > 256 ||
            c.TelegramWatchReceivers.Any(r => r is null || !ValidId(r.ClientId) || !ValidId(r.AgentId) ||
                (r.DisplayName is { } name && (name.Length > 80 || !ValidText(name))) ||
                r.ClientId is "shared-application" or "local-operator" || !r.ValidTransport(c.Host.Port)) ||
            c.TelegramWatchCircles is not { IsValid: true } ||
            c.TelegramWatchReceivers.Any(r => r.KeyIds is { } links && (links.IsDefaultOrEmpty || links.Length > 256 ||
                links.Any(id => !ValidId(id) || !watchedKeys.Add(id)))) ||
            c.TelegramWatchReceivers.GroupBy(r => r.ClientId).Any(group => group.Count() > 1 && group.Any(r => r.KeyIds == null)) ||
            c.TelegramWatchReceivers.Where(r => !r.IsGrok).GroupBy(r => (r.ClientId, r.AgentId)).Any(g => g.Count() > 1))
            return SettingsError.InvalidConfiguration;
        if (!ValidElementRooms(c.ElementReadAllowlist) || !ValidElementRooms(c.ElementWriteAllowlist))
            return SettingsError.InvalidConfiguration;
        if (c.ElementIdentity is null || c.ElementIdentity.Length > 512 ||
            c.ElementIdentity.Any(char.IsControl)) return SettingsError.InvalidConfiguration;
        if (validateTelegramBot && TelegramBotError(c.TelegramBot, c.Modules.TelegramBot) is not null)
            return SettingsError.InvalidConfiguration;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in settings.Keys)
        {
            if (key is null || !ValidId(key.KeyId) || !ids.Add(key.KeyId) || !ValidId(key.ClientId) ||
                (key.DisplayName is { } label && (key.Role == KeyRole.Operator || label.Length > 80 || !ValidText(label))) ||
                !Enum.IsDefined(key.Role) || key.Secret is null || key.Scopes.IsDefault || key.Scopes.Length > 100)
                return SettingsError.InvalidConfiguration;
            var value = key.Secret.Reveal();
            if (value.Length is < 32 or > 4096 || value.Any(ch => ch <= 32 || ch > 126) || value == key.ClientId || value == key.KeyId || !secrets.Add(value))
                return SettingsError.InvalidConfiguration;
            if ((key.Role == KeyRole.SharedApplication && key.ClientId != "shared-application") ||
                (key.Role == KeyRole.Operator && key.ClientId != "local-operator") ||
                (key.Role == KeyRole.Client && key.ClientId is "shared-application" or "local-operator"))
                return SettingsError.InvalidConfiguration;
            if (key.Role == KeyRole.Operator && key.Scopes.Length == 0) return SettingsError.InvalidConfiguration;
            foreach (var scope in key.Scopes)
            {
                if (scope is null || !ValidId(scope.ModuleId) || !Enum.IsDefined(scope.Operation) ||
                    (key.Role != KeyRole.Operator && scope.Operation == Operation.Admin) ||
                    (key.Role == KeyRole.Operator && (scope.ModuleId != "host" || scope.Operation != Operation.Admin)))
                    return SettingsError.InvalidConfiguration;
            }
        }
        if (settings.Keys.Any(k => secrets.Contains(k.ClientId) || secrets.Contains(k.KeyId) ||
            (k.DisplayName is not null && secrets.Contains(k.DisplayName))))
            return SettingsError.InvalidConfiguration;
        return SettingsError.None;
    }

    // Fixed messages deliberately contain no values from the configuration.
    public static string? TelegramBotError(TelegramBotSettings? bot, bool enabled)
    {
        if (bot is null) return "Отсутствует раздел telegramBot.";
        if (bot.Bots == null && !TelegramBotSettings.ValidSlot(bot.TokenSlot)) return "tokenSlot: неверный слот токена.";
        if (bot.OwnerUserIds.IsDefault || bot.OwnerUserIds.Any(id => id <= 0) ||
            bot.OwnerUserIds.Distinct().Count() != bot.OwnerUserIds.Length)
            return "ownerUserIds: нужны уникальные положительные ID пользователей.";
        if (bot.GuestUserIds.IsDefault || bot.GuestUserIds.Any(id=>id<=0 || bot.OwnerUserIds.Contains(id)) ||
            bot.GuestUserIds.Distinct().Count()!=bot.GuestUserIds.Length)
            return "guestUserIds: укажите уникальные положительные ID, отличные от владельцев.";
        if (enabled && bot.OwnerUserIds.IsEmpty) return "ownerUserIds: у включённого бота должен быть владелец.";
        if (enabled && bot.NotifyChatId == 0) return "notifyChatId: укажите чат уведомлений.";
        if (bot.CommandChatIds.IsDefault || bot.CommandChatIds.Any(id => id == 0) ||
            bot.CommandChatIds.Distinct().Count() != bot.CommandChatIds.Length)
            return "commandChatIds: нужны уникальные ненулевые ID чатов.";
        if (bot.RateLimitPerMinute <= 0 || bot.HistoryRetentionDays <= 0 || bot.DecisionTtlHours <= 0)
            return "Лимит сообщений, срок истории и срок развилки должны быть положительными.";
        if (bot.Agents.IsDefault || bot.Projects.IsDefault) return "agents и projects должны быть массивами.";
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in bot.Agents)
        {
            if (agent is null || !ValidId(agent.Id) || !ids.Add(agent.Id))
                return "agents: ID агента должен быть допустимым и уникальным.";
            if (!ValidText(agent.Name) || agent.Aliases.IsDefault) return "agents: укажите имя и массив aliases.";
            foreach (var alias in agent.Aliases)
                if (!ValidText(alias) || !aliases.Add(alias)) return "agents: алиасы должны быть непустыми и уникальными без учёта регистра.";
        }
        if (bot.Bots is { IsDefault: true } || enabled && bot.Profiles.IsEmpty)
            return "bots: добавьте хотя бы одного бота.";
        var slots = new HashSet<string>(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var botNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in bot.Profiles)
        {
            if (profile == null || !TelegramBotSettings.ValidSlot(profile.TokenSlot) || !slots.Add(profile.TokenSlot))
                return "tokenSlot: нужен отдельный слот токена для каждого бота.";
            if (!ValidText(profile.Name) || profile.Name.Length > 80 || !botNames.Add(profile.Name))
                return "bots: укажите уникальные названия ботов длиной до 80 символов.";
            if (profile.KeyIds.IsDefault || profile.KeyIds.Any(id => !ValidId(id) || !linked.Add(id)))
                return "bots: ключ можно привязать только к одному боту.";
            foreach (var reference in new[] { profile.DefaultTalkTarget, profile.RelayAgentId, profile.DecisionHandlerAgentId })
                if (reference is null || (reference.Length == 0 ? enabled : !ids.Contains(reference)))
                    return "defaultTalkTarget, relayAgentId и decisionHandlerAgentId должны ссылаться на существующих агентов.";
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in bot.Projects)
        {
            if (project is null || !ValidText(project.Name) || !names.Add(project.Name) ||
                project.CwdPrefixes.IsDefaultOrEmpty ||
                project.CwdPrefixes.Any(prefix => !ValidText(prefix)))
                return "projects: нужны уникальное имя и непустой список cwdPrefixes.";
        }
        return null;
    }

    private static bool ValidText(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text == text.Trim() && !text.Any(char.IsControl);

    private static bool ValidPeers(System.Collections.Immutable.ImmutableArray<TelegramPeerAllowEntry> peers)
    {
        if (peers.IsDefault || peers.Length > 10000) return false;
        var seen = new HashSet<(string, long)>();
        foreach (var peer in peers)
        {
            if (peer is null || peer.PeerId < 1 ||
                peer.PeerType is null ||
                !new[] { "user", "chat", "channel" }.Contains(peer.PeerType, StringComparer.OrdinalIgnoreCase) ||
                !seen.Add((peer.PeerType.ToLowerInvariant(), peer.PeerId)))
                return false;
        }
        return true;
    }

    private static bool ValidElementRooms(System.Collections.Immutable.ImmutableArray<ElementRoomAllowEntry> rooms)
    {
        if (rooms.IsDefault || rooms.Length > 1000) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var room in rooms)
            if (room is null || string.IsNullOrWhiteSpace(room.RoomId) ||
                room.RoomId.Length > 255 || !room.RoomId.StartsWith('!') ||
                room.RoomId.IndexOf(':') is < 2 ||
                room.RoomId.LastIndexOf(':') == room.RoomId.Length - 1 ||
                room.RoomId.Any(char.IsWhiteSpace) ||
                !seen.Add(room.RoomId)) return false;
        return true;
    }

    private static bool ValidId(string? id) => id is not null && Identifier().IsMatch(id);
    private static bool ValidStorageRoot(string? root)
    {
        if (root is null || root.Length > 1024) return false;
        if (root.Length == 0) return true;
        try
        {
            if (!Path.IsPathFullyQualified(root)) return false;
            var full = Path.GetFullPath(root);
            return full != Path.GetPathRoot(full);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }
    private static bool ValidOrigin(string? origin) =>
        origin is not null && Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Host.Length != 0 &&
        !origin.Contains('*') && string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
}
