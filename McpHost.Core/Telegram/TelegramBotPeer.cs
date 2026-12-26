using System.Runtime.CompilerServices;

namespace McpHost.Core.Telegram;

public enum TelegramBotPeerKind { User, Group, Supergroup, Channel }

// Local Tray metadata. Do not expose contacts through MCP or persist this directory in settings.
public sealed record TelegramBotPeer(long Id, string Title, TelegramBotPeerKind Kind)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Username { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName
    {
        get
        {
            var handle = Username?.Trim().TrimStart('@');
            if (string.IsNullOrEmpty(handle)) return Title;
            return string.Equals(Title.TrimStart('@'), handle, StringComparison.OrdinalIgnoreCase)
                ? "@" + handle : $"{Title} · @{handle}";
        }
    }

    // https://core.telegram.org/api/bots/ids — the same raw ID can belong to three different peers.
    public static TelegramBotPeer? FromDialog(TelegramDialogSummary dialog)
    {
        var id = dialog.PeerId;
        if (id <= 0) return null;
        return dialog.PeerType switch
        {
            "user" when id <= 0xffffffffff && dialog.FolderState?.IsBot != true =>
                new(id, dialog.Title, TelegramBotPeerKind.User) { Username = dialog.Username },
            "chat" when id < 1_000_000_000_000 => new(-id, dialog.Title, TelegramBotPeerKind.Group),
            "channel" when id is <= 997_852_516_352 or >= 1_002_147_483_649 and <= 3_000_000_000_000 =>
                new(-1_000_000_000_000 - id, dialog.Title, dialog.FolderState?.IsGroup == true
                    ? TelegramBotPeerKind.Supergroup : TelegramBotPeerKind.Channel),
            _ => null
        };
    }

    // Release the shared Telegram gate between pages. Do not mix data from different logins.
    public static async IAsyncEnumerable<IReadOnlyList<TelegramBotPeer>> ReadPagesAsync(
        TelegramSessionManager session, long accountId, [EnumeratorCancellation] CancellationToken token = default)
    {
        void CheckSession()
        {
            token.ThrowIfCancellationRequested();
            if (session.ConnectedAccountId != accountId) throw new TelegramPeerUnavailableException();
        }

        CheckSession();
        var contacts = await session.ListBotContactsAsync(token).ConfigureAwait(false);
        CheckSession();
        var seen = new HashSet<long> { accountId };
        if (contacts.Value is { } people)
            yield return people.Where(p => p.Id is > 0 and <= 0xffffffffff && seen.Add(p.Id)).ToArray();

        for (var folder = 0; folder <= 1; folder++)
        {
            string? cursor = null;
            do
            {
                CheckSession();
                var result = await session.ListDialogsAsync(new(99, cursor, folder), token).ConfigureAwait(false);
                CheckSession();
                if (result.Value is not { } page) throw new TelegramPeerUnavailableException();
                yield return page.Dialogs.Select(FromDialog).OfType<TelegramBotPeer>()
                    .Where(p => seen.Add(p.Id)).ToArray();
                cursor = page.NextCursor;
            } while (cursor is not null);
        }
        if (!contacts.IsSuccess) throw new TelegramPeerUnavailableException();
    }
}
