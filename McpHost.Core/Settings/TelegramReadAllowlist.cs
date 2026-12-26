using System.Collections.Immutable;
using McpHost.Core.Telegram;

namespace McpHost.Core.Settings;

public static class TelegramReadAllowlist
{
    public static bool IsConfigured(ImmutableArray<TelegramPeerAllowEntry> entries)
        => !entries.IsDefaultOrEmpty;

    public static bool Allows(ImmutableArray<TelegramPeerAllowEntry> entries, TelegramPeer peer)
        => IsConfigured(entries) && entries.Any(entry =>
            entry.PeerId == peer.Id &&
            string.Equals(entry.PeerType, peer.Type, StringComparison.OrdinalIgnoreCase));

    public static ImmutableArray<TelegramPeerAllowEntry> Normalize(ImmutableArray<TelegramPeerAllowEntry> entries)
        => entries.IsDefaultOrEmpty ? [] : entries
            .Select(entry => entry is null ? null! : entry with { PeerType = entry.PeerType?.ToLowerInvariant() ?? "" })
            .DistinctBy(entry => entry is null ? ("", 0L) : (entry.PeerType, entry.PeerId))
            .ToImmutableArray();
}
