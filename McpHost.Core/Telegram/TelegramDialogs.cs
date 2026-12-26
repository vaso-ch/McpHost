namespace McpHost.Core.Telegram;

public sealed record TelegramDialogQuery(int Limit, string? Cursor, int FolderId);
public sealed record TelegramDialogSummary(long PeerId, string PeerType, string Title, int Unread,
    [property: System.Text.Json.Serialization.JsonIgnore] TelegramFolderPeerState? FolderState = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Username { get; init; }
}
public sealed record TelegramDialogPage(IReadOnlyList<TelegramDialogSummary> Dialogs, string? NextCursor);
public sealed record TelegramFolderSummary(int Id, string Title,
    [property: System.Text.Json.Serialization.JsonIgnore] TelegramFolderRules? Rules = null);

public sealed record TelegramFolderPeerState(TelegramPeer Peer, bool IsContact, bool IsBot,
    bool IsGroup, bool IsBroadcast, bool IsMuted, bool IsRead, bool IsArchived);

public sealed record TelegramFolderRules(
    IReadOnlySet<TelegramPeer> IncludedPeers, IReadOnlySet<TelegramPeer> ExcludedPeers,
    bool Contacts, bool NonContacts, bool Groups, bool Broadcasts, bool Bots,
    bool ExcludeMuted, bool ExcludeRead, bool ExcludeArchived)
{
    public bool HasDynamicTypes => Contacts || NonContacts || Groups || Broadcasts || Bots;

    public bool Includes(TelegramFolderPeerState peer)
    {
        if (ExcludedPeers.Contains(peer.Peer)) return false;
        if (IncludedPeers.Contains(peer.Peer)) return true;
        if ((ExcludeArchived && peer.IsArchived) || (ExcludeMuted && peer.IsMuted) ||
            (ExcludeRead && peer.IsRead)) return false;
        return peer.IsBot ? Bots : peer.IsGroup ? Groups : peer.IsBroadcast ? Broadcasts
            : peer.IsContact ? Contacts : NonContacts;
    }
}

public sealed class TelegramPeerUnavailableException : Exception
{
    public TelegramPeerUnavailableException() : base("Telegram peer unavailable.") { }
}
