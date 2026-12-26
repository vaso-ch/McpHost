namespace McpHost.Core.Telegram;

public sealed record TelegramCatalogEntry(long PeerId, string PeerType, string Kind, string Title,
    IReadOnlyList<TelegramFolderSummary> Folders);
public sealed record TelegramCatalogPage(IReadOnlyList<TelegramCatalogEntry> Dialogs, string? NextCursor);

// One per Telegram connection. Calls are serialized by TelegramApiGate.
internal sealed class TelegramDialogCatalog(TimeProvider clock)
{
    private sealed record Cursor(string ClientId, DateTimeOffset ExpiresAt, IReadOnlyList<TelegramFolderSummary> Folders,
        int FolderId, string? SourceCursor, TelegramCatalogEntry[] Pending);

    private readonly Dictionary<string, Cursor> _cursors = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public async Task<TelegramCatalogPage> ReadAsync(ITelegramConnection connection, string clientId,
        int limit, string? cursor, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        Cursor state;
        if (cursor is null)
            state = new(clientId, default, await connection.ListFoldersAsync(token).ConfigureAwait(false), 0, null, []);
        else if (!_cursors.TryGetValue(cursor, out state!) || state.ClientId != clientId ||
            state.ExpiresAt <= clock.GetUtcNow())
            throw new TelegramPeerUnavailableException();

        var pending = new List<TelegramCatalogEntry>(state.Pending);
        var folderId = state.FolderId;
        var offset = state.SourceCursor;
        // Scan Main and Archived once. Custom folders overlap and can also contain contacts
        // without dialogs. Evaluate their rules on each actual dialog instead of listing each folder.
        while (pending.Count <= limit && folderId <= 1)
        {
            token.ThrowIfCancellationRequested();
            var page = await connection.ListDialogsAsync(new(99, offset, folderId), token).ConfigureAwait(false);
            foreach (var dialog in page.Dialogs)
            {
                var peer = dialog.FolderState ?? throw new TelegramPeerUnavailableException();
                var memberships = state.Folders.Where(folder => folder.Id == folderId ||
                    (folder.Id > 1 && folder.Rules?.Includes(peer) == true)).ToArray();
                var kind = dialog.PeerType switch
                {
                    "chat" => "group",
                    "channel" => peer.IsGroup ? "supergroup" : "channel",
                    _ => peer.IsBot ? "bot" : "user"
                };
                pending.Add(new(dialog.PeerId, dialog.PeerType, kind, dialog.Title, memberships));
            }
            offset = page.NextCursor;
            if (offset is null) folderId++;
        }

        if (cursor is not null) _cursors.Remove(cursor);
        if (pending.Count <= limit) return new(pending, null);
        var next = Guid.NewGuid().ToString("N");
        _cursors[next] = new(clientId, clock.GetUtcNow().AddMinutes(15), state.Folders, folderId, offset,
            pending.Skip(limit).ToArray());
        _order.Enqueue(next);
        while (_order.Count > 256) _cursors.Remove(_order.Dequeue());
        return new(pending.Take(limit).ToArray(), next);
    }
}
