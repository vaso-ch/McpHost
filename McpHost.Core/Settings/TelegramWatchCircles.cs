using System.Collections.Immutable;

namespace McpHost.Core.Settings;

public sealed record TelegramWatchCircles
{
    public ImmutableArray<long> CloseUserIds { get; init; } = [];
    public ImmutableArray<long> MiddleUserIds { get; init; } = [];
    public bool AllowCloseDrafts { get; init; }

    internal bool IsValid => !CloseUserIds.IsDefault && !MiddleUserIds.IsDefault &&
        CloseUserIds.Concat(MiddleUserIds).All(id => id > 0) &&
        CloseUserIds.Union(MiddleUserIds).Count() == CloseUserIds.Length + MiddleUserIds.Length;
}
