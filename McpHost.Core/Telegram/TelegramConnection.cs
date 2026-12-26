using TL;
using System.Globalization;

namespace McpHost.Core.Telegram;

public interface ITelegramConnection : IAsyncDisposable
{
    long AccountId { get; }
    bool IsConnected { get; }
    Task LoginAsync(CancellationToken cancellationToken);
    Task<TelegramUserProfile> GetMeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TelegramBotPeer>> ListBotContactsAsync(CancellationToken cancellationToken);
    Task<TelegramDialogPage> ListDialogsAsync(TelegramDialogQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<TelegramFolderSummary>> ListFoldersAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TelegramFolderSummary>>([new(0, "Main"), new(1, "Archived")]);
    Task<TelegramMessagePage> GetHistoryAsync(TelegramHistoryQuery query, CancellationToken cancellationToken);
    Task<TelegramMessageSummary> GetMessageAsync(TelegramGetMessageQuery query, CancellationToken cancellationToken);
    Task<TelegramDownloadedMedia> DownloadMediaAsync(TelegramDownloadMediaQuery query, Stream? output,
        long maxBytes, CancellationToken cancellationToken);
    Task<TelegramDeleteReceipt> DeleteMessageAsync(TelegramDeleteMessageQuery query, CancellationToken cancellationToken);
    Task<TelegramBulkDeleteReceipt> BulkDeleteMessagesAsync(TelegramBulkDeleteQuery query, CancellationToken cancellationToken);
    Task<TelegramSearchPage> SearchMessagesAsync(TelegramSearchQuery query, CancellationToken cancellationToken);
    Task<TelegramSendReceipt> SendMessageAsync(TelegramSendQuery query, CancellationToken cancellationToken);
}

public interface ITelegramConnectionFactory
{
    ITelegramConnection Create(TelegramSettings settings, Stream session, ITelegramLoginPrompt? prompt, CancellationToken cancellationToken);
}

public sealed class WTelegramConnectionFactory : ITelegramConnectionFactory
{
    internal static bool DownloadAllowed(Message message) =>
        !message.flags.HasFlag(Message.Flags.noforwards) && message.media switch
        {
            MessageMediaPhoto { photo: Photo, ttl_seconds: 0 } => true,
            MessageMediaDocument { document: Document, ttl_seconds: 0 } => true,
            _ => false
        };

    internal static InputMediaTodo ChecklistMedia(TelegramChecklistDraft draft) => new()
    {
        todo = new TodoList
        {
            title = new TextWithEntities { text = draft.Title, entities = [] },
            flags = (draft.OthersCanAppend ? TodoList.Flags.others_can_append : 0) |
                (draft.OthersCanComplete ? TodoList.Flags.others_can_complete : 0),
            list = draft.Items.Select((text, index) => new TodoItem
            {
                id = index + 1, title = new TextWithEntities { text = text, entities = [] }
            }).ToArray()
        }
    };

    public ITelegramConnection Create(TelegramSettings settings, Stream session, ITelegramLoginPrompt? prompt, CancellationToken cancellationToken)
        => new Connection(settings, session, prompt, cancellationToken);

    internal static async Task<TelegramBulkDeleteReceipt> DeleteBatchesAsync(TelegramBulkDeleteQuery query,
        Func<int[], Task<Messages_MessagesBase>> getBatch, Func<int[], Task<int>> deleteBatch,
        CancellationToken cancellationToken)
    {
        var ids = query.MessageIds.ToArray();
        // Classify all IDs before the first delete. A message in a different peer still rejects
        // the whole request because the basic-chat delete RPC has no peer argument.
        var existing = new List<int>(ids.Length);
        var notDeleted = new List<int>();
        foreach (var chunk in ids.Chunk(100))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = await getBatch(chunk).ConfigureAwait(false);
                Classify(chunk, response);
            }
            catch (RpcException ex) when (ex.Message == "MESSAGE_ID_INVALID")
            {
                // Telegram may reject a mixed batch without identifying the bad ID.
                foreach (var id in chunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try { Classify([id], await getBatch([id]).ConfigureAwait(false)); }
                    catch (RpcException itemError) when (itemError.Message == "MESSAGE_ID_INVALID")
                    { notDeleted.Add(id); }
                }
            }
        }

        if (existing.Count == 0) return new("not_deleted", [], [], [], notDeleted);
        var toDelete = existing.ToArray();
        var deleted = new List<int>(toDelete.Length);
        for (var offset = 0; offset < toDelete.Length; offset += 100)
        {
            if (cancellationToken.IsCancellationRequested)
                return new("partial", deleted, [], toDelete[offset..], notDeleted);
            var chunk = toDelete.Skip(offset).Take(100).ToArray();
            try
            {
                var ptsCount = await deleteBatch(chunk).ConfigureAwait(false);
                if (ptsCount == 0) notDeleted.AddRange(chunk);
                else deleted.AddRange(chunk);
            }
            catch (Exception)
            {
                // The failed request may have reached Telegram; never claim these IDs were deleted.
                return new("OUTCOME_UNKNOWN", deleted, chunk, toDelete[(offset + chunk.Length)..], notDeleted);
            }
        }
        return new(notDeleted.Count == ids.Length ? "not_deleted" : notDeleted.Count > 0 ? "partial" : "deleted",
            deleted, [], [], notDeleted);

        void Classify(int[] batch, Messages_MessagesBase response)
        {
            foreach (var id in batch)
            {
                var message = response.Messages.FirstOrDefault(item => item.ID == id);
                if (message is null or MessageEmpty) { notDeleted.Add(id); continue; }
                if (!MatchesPeer(message.Peer, query.Peer)) throw new TelegramPeerUnavailableException();
                existing.Add(id);
            }
        }
    }

    private static bool MatchesPeer(Peer? peer, TelegramPeer requested) => peer switch
    {
        PeerUser user => requested.Type == "user" && user.user_id == requested.Id,
        PeerChat chat => requested.Type == "chat" && chat.chat_id == requested.Id,
        PeerChannel channel => requested.Type == "channel" && channel.channel_id == requested.Id,
        _ => false
    };

    private sealed class Connection : ITelegramConnection
    {
        private readonly WTelegram.Client _client;
        private readonly bool _interactive;
        private readonly Dictionary<string, DialogCursor> _dialogCursors = new(StringComparer.Ordinal);
        private readonly Queue<string> _cursorOrder = new();
        private readonly Dictionary<TelegramPeer, InputPeer> _peers = new();
        private readonly Dictionary<TelegramPeer, TelegramFolderPeerState> _folderPeerStates = new();
        private readonly Dictionary<int, DialogFilterBase> _folderFilters = new();
        private Dictionary<TelegramPeer, TelegramDialogSummary>? _folderCandidates;
        private DateTimeOffset _folderCandidatesExpiresAt;
        private readonly Dictionary<string, CustomFolderCursor> _customFolderCursors = new(StringComparer.Ordinal);
        private readonly Queue<string> _customFolderCursorOrder = new();
        private readonly Dictionary<string, HistoryCursor> _historyCursors = new(StringComparer.Ordinal);
        private readonly Queue<string> _historyCursorOrder = new();
        private readonly Dictionary<string, SearchCursor> _searchCursors = new(StringComparer.Ordinal);
        private readonly Queue<string> _searchCursorOrder = new();
        public Connection(TelegramSettings settings, Stream session, ITelegramLoginPrompt? prompt, CancellationToken token)
        {
            // The default logger can print phone numbers, API data and exception text.
            WTelegram.Helpers.Log = static (_, _) => { };
            _interactive = prompt is not null;
            _client = new WTelegram.Client(what => what switch
            {
                "api_id" => settings.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "api_hash" => settings.ApiHash.Reveal(),
                "phone_number" => prompt is null ? throw new TelegramAuthenticationRequiredException() : settings.Phone.Reveal(),
                "user_id" => "-1", // Restore the stored account without asking for a phone number.
                "verification_code" => Ask(TelegramPrompt.VerificationCode),
                "password" => Ask(TelegramPrompt.Password),
                "email" => Ask(TelegramPrompt.Email),
                "email_verification_code" => Ask(TelegramPrompt.EmailCode),
                "first_name" or "last_name" => throw new TelegramAuthenticationRequiredException(), // No account creation.
                _ => null
            }, session);
            _client.TcpHandler = async (host, port) =>
            {
                var tcp = new System.Net.Sockets.TcpClient();
                try { await tcp.ConnectAsync(host, port, token).ConfigureAwait(false); return tcp; }
                catch { tcp.Dispose(); throw; }
            };
            _client.MaxAutoReconnects = 0;
            _client.MaxCodePwdAttempts = 1;
            _client.FloodRetryThreshold = 0;
            _client.DisableUpdates();

            string Ask(TelegramPrompt kind)
            {
                token.ThrowIfCancellationRequested();
                if (prompt is null) throw new TelegramAuthenticationRequiredException();
                return prompt.RequestAsync(kind, token).GetAwaiter().GetResult();
            }
        }
        public bool IsConnected => _client.User is not null && !_client.Disconnected;
        public long AccountId => _client.UserId;
        public async Task<IReadOnlyList<TelegramFolderSummary>> ListFoldersAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _client.Messages_GetDialogFilters().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _folderFilters.Clear();
            _folderCandidates = null;
            foreach (var filter in response.filters.Where(filter => filter is not null && filter.ID > 1))
                _folderFilters[filter.ID] = filter;
            return [new(0, "Main"), new(1, "Archived"),
                .. response.filters.Where(filter => filter is not null && filter.ID > 1)
                    .Select(filter => new TelegramFolderSummary(filter!.ID, filter.Title?.text ?? $"Folder {filter.ID}",
                        BuildFolderRules(filter)))
                    .DistinctBy(folder => folder.Id)];
        }
        public async Task LoginAsync(CancellationToken cancellationToken)
        {
            if (!_interactive && _client.UserId == 0) throw new TelegramAuthenticationRequiredException();
            try
            {
                // No implicit logout/relogin when a saved authorization has been revoked.
                await _client.LoginUserIfNeeded(reloginOnFailedResume: false).ConfigureAwait(false);
                var users = await _client.Users_GetUsers(InputUser.Self).ConfigureAwait(false);
                if (users is not [User]) throw new TelegramAuthenticationRequiredException();
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (RpcException ex) when (ex.Code == 401 || ex.Message is "SESSION_REVOKED" or "AUTH_KEY_UNREGISTERED")
            { throw new TelegramAuthenticationRequiredException(); }
        }
        public async Task<TelegramUserProfile> GetMeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var users = await _client.Users_GetUsers(InputUser.Self).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (users is not [User user]) throw new TelegramAuthenticationRequiredException();
                return new(user.id, user.username, user.first_name, user.last_name,
                    user.IsBot, user.flags.HasFlag(User.Flags.premium));
            }
            catch (RpcException ex) when (ex.Code == 401 || ex.Message is "SESSION_REVOKED" or "AUTH_KEY_UNREGISTERED")
            { throw new TelegramAuthenticationRequiredException(); }
        }

        public async Task<TelegramDialogPage> ListDialogsAsync(TelegramDialogQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.FolderId > 1) return await ListCustomFolderDialogsAsync(query, cancellationToken).ConfigureAwait(false);
            DialogCursor? offset = null;
            if (query.Cursor is not null)
            {
                if (!_dialogCursors.TryGetValue(query.Cursor, out offset) ||
                    offset.FolderId != query.FolderId || offset.ExpiresAt <= DateTimeOffset.UtcNow)
                    throw new TelegramPeerUnavailableException();
            }
            Messages_DialogsBase response;
            try
            {
                response = await _client.Messages_GetDialogs(
                    offset_date: offset?.Date ?? default, offset_id: offset?.TopMessage ?? 0,
                    offset_peer: offset?.Peer, limit: Math.Min(query.Limit + 1, 100), folder_id: query.FolderId,
                    exclude_pinned: offset is not null).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Code is 400 or 403)
            { throw new TelegramPeerUnavailableException(); }
            cancellationToken.ThrowIfCancellationRequested();

            var (users, chats) = response switch
            {
                Messages_DialogsSlice slice => (slice.users, slice.chats),
                Messages_Dialogs full => (full.users, full.chats),
                _ => throw new TelegramPeerUnavailableException()
            };
            var dialogs = new List<TelegramDialogSummary>(query.Limit);
            var projectedPeers = new List<(TelegramPeer Key, InputPeer Peer)>();
            InputPeer? lastPeer = null;
            Dialog? lastDialog = null;
            var consumed = 0;
            foreach (var entry in response.Dialogs)
            {
                if (dialogs.Count == query.Limit) break;
                consumed++;
                if (entry is DialogFolder) continue; // Folder header is not a peer or a requested item.
                if (entry is not Dialog dialog || !TryProject(dialog, users, chats, out var summary, out var peer))
                    throw new TelegramPeerUnavailableException();
                var state = RememberFolderPeer(dialog, users, chats, summary, peer, query.FolderId == 1);
                dialogs.Add(summary with { FolderState = state });
                projectedPeers.Add((state.Peer, peer));
                lastPeer = peer;
                lastDialog = dialog;
            }
            var seen = (offset?.Seen ?? 0) + consumed;
            var more = response.Dialogs.Length > consumed ||
                response is Messages_DialogsSlice page && page.count > seen;
            if (!more)
            {
                foreach (var (key, inputPeer) in projectedPeers) _peers[key] = inputPeer;
                return new(dialogs, null);
            }
            if (lastDialog is null || lastPeer is null) throw new TelegramPeerUnavailableException();
            foreach (var (key, inputPeer) in projectedPeers) _peers[key] = inputPeer;

            var date = response.Messages.FirstOrDefault(message =>
                message.ID == lastDialog.top_message && message.Peer is not null &&
                message.Peer.ID == lastDialog.peer.ID &&
                message.Peer.GetType() == lastDialog.peer.GetType())?.Date ?? default;
            var token = Guid.NewGuid().ToString("N");
            _dialogCursors[token] = new(date, lastDialog.top_message, lastPeer, query.FolderId, seen,
                DateTimeOffset.UtcNow.AddMinutes(15));
            _cursorOrder.Enqueue(token);
            while (_cursorOrder.Count > 256) _dialogCursors.Remove(_cursorOrder.Dequeue());
            return new(dialogs, token);
        }

        private TelegramFolderPeerState RememberFolderPeer(Dialog dialog, Dictionary<long, User> users,
            Dictionary<long, ChatBase> chats, TelegramDialogSummary summary, InputPeer inputPeer, bool archived)
        {
            var key = new TelegramPeer(summary.PeerType, summary.PeerId);
            var user = dialog.peer is PeerUser userPeer && users.TryGetValue(userPeer.user_id, out var foundUser) ? foundUser : null;
            var channel = dialog.peer is PeerChannel channelPeer && chats.TryGetValue(channelPeer.channel_id, out var foundChat) ? foundChat as Channel : null;
            _peers[key] = inputPeer;
            return _folderPeerStates[key] = new(key,
                user?.flags.HasFlag(User.Flags.contact) == true,
                user?.flags.HasFlag(User.Flags.bot) == true,
                dialog.peer is PeerChat || channel?.flags.HasFlag(Channel.Flags.megagroup) == true,
                channel?.flags.HasFlag(Channel.Flags.broadcast) == true,
                dialog.notify_settings?.mute_until > DateTime.UtcNow,
                dialog.unread_count == 0 && !dialog.flags.HasFlag(Dialog.Flags.unread_mark), archived);
        }

        private async Task<TelegramDialogPage> ListCustomFolderDialogsAsync(TelegramDialogQuery query,
            CancellationToken cancellationToken)
        {
            if (query.Limit is < 1 or > 100) throw new TelegramPeerUnavailableException();
            if (query.Cursor is not null)
            {
                if (!_customFolderCursors.Remove(query.Cursor, out var saved) ||
                    saved.FolderId != query.FolderId || saved.ExpiresAt <= DateTimeOffset.UtcNow)
                    throw new TelegramPeerUnavailableException();
                return PageCustomFolder(saved.Dialogs, saved.NextIndex, query);
            }
            if (!_folderFilters.TryGetValue(query.FolderId, out var filter))
            {
                await ListFoldersAsync(cancellationToken).ConfigureAwait(false);
                if (!_folderFilters.TryGetValue(query.FolderId, out filter)) throw new TelegramPeerUnavailableException();
            }
            var rules = BuildFolderRules(filter);
            var all = rules.HasDynamicTypes
                ? await GetFolderCandidatesAsync(cancellationToken).ConfigureAwait(false)
                : new Dictionary<TelegramPeer, TelegramDialogSummary>();
            await AddExplicitFolderPeersAsync(filter, all, cancellationToken).ConfigureAwait(false);
            var selected = all.Where(entry => _folderPeerStates.TryGetValue(entry.Key, out var state) && rules.Includes(state))
                .Select(entry => entry.Value).ToArray();
            return PageCustomFolder(selected, 0, query);
        }

        private async Task<Dictionary<TelegramPeer, TelegramDialogSummary>> GetFolderCandidatesAsync(
            CancellationToken cancellationToken)
        {
            if (_folderCandidates is not null && _folderCandidatesExpiresAt > DateTimeOffset.UtcNow)
                return _folderCandidates;
            var all = new Dictionary<TelegramPeer, TelegramDialogSummary>();
            foreach (var peerFolder in new[] { 0, 1 })
            {
                string? cursor = null;
                do
                {
                    var page = await ListDialogsAsync(new(99, cursor, peerFolder), cancellationToken).ConfigureAwait(false);
                    foreach (var dialog in page.Dialogs)
                        all[new(dialog.PeerType, dialog.PeerId)] = dialog;
                    cursor = page.NextCursor;
                } while (cursor is not null);
            }
            await AddContactsAsync(all, cancellationToken).ConfigureAwait(false);
            _folderCandidates = all;
            _folderCandidatesExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
            return all;
        }

        private async Task<IEnumerable<User>> ReadContactsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contacts = await _client.Contacts_GetContacts(0).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return contacts is null ? [] : contacts.users.Values;
        }

        public async Task<IReadOnlyList<TelegramBotPeer>> ListBotContactsAsync(CancellationToken cancellationToken)
        {
            var contacts = await ReadContactsAsync(cancellationToken).ConfigureAwait(false);
            return contacts.Where(user => !user.IsBot && !user.flags.HasFlag(User.Flags.deleted))
                .Select(user => new TelegramBotPeer(user.id, UserTitle(user), TelegramBotPeerKind.User) { Username = user.MainUsername }).ToArray();
        }

        private async Task AddContactsAsync(Dictionary<TelegramPeer, TelegramDialogSummary> all,
            CancellationToken cancellationToken)
        {
            foreach (var user in await ReadContactsAsync(cancellationToken).ConfigureAwait(false))
                AddUserWithoutDialog(user, all, isContact: true);
        }

        private static string UserTitle(User user)
        {
            var title = string.Join(" ", new[] { user.first_name, user.last_name }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            return title.Length == 0 ? user.MainUsername ?? "User" : title;
        }

        private void AddUserWithoutDialog(User user, Dictionary<TelegramPeer, TelegramDialogSummary> all,
            bool isContact = false)
        {
            var key = new TelegramPeer("user", user.id);
            if (all.ContainsKey(key))
            {
                if (isContact && _folderPeerStates.TryGetValue(key, out var existing))
                    _folderPeerStates[key] = existing with { IsContact = true };
                return;
            }
            InputPeer inputPeer;
            try { inputPeer = user.ToInputPeer(); }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException) { return; }
            all[key] = new(user.id, "user", UserTitle(user), 0) { Username = user.MainUsername };
            _peers[key] = inputPeer;
            _folderPeerStates[key] = new(key, isContact || user.flags.HasFlag(User.Flags.contact),
                user.flags.HasFlag(User.Flags.bot), false, false, false, true, false);
        }

        private async Task AddExplicitFolderPeersAsync(DialogFilterBase filter,
            Dictionary<TelegramPeer, TelegramDialogSummary> all, CancellationToken cancellationToken)
        {
            var missing = filter.IncludePeers.Concat(filter.PinnedPeers)
                .Where(peer => FolderKey(peer) is { } key && !all.ContainsKey(key))
                .DistinctBy(FolderKey).ToArray();
            var missingUsers = missing.OfType<InputPeerUser>().ToArray();
            foreach (var batch in missingUsers.Chunk(100))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var users = await _client.Users_GetUsers(batch.Select(peer => (InputUserBase)new InputUser(peer.user_id, peer.access_hash)).ToArray()).ConfigureAwait(false);
                    foreach (var user in users.OfType<User>()) AddUserWithoutDialog(user, all);
                }
                catch (RpcException ex) when (ex.Code is 400 or 403) { }
            }
            foreach (var batch in missing.Where(peer => FolderKey(peer) is { } key && !all.ContainsKey(key)).Chunk(50))
                await LoadBatchAsync(batch).ConfigureAwait(false);

            async Task LoadBatchAsync(InputPeer[] batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Messages_PeerDialogs response;
                try
                {
                    response = await _client.Messages_GetPeerDialogs(batch.Select(peer => (InputDialogPeerBase)new InputDialogPeer { peer = peer }).ToArray()).ConfigureAwait(false);
                }
                catch (RpcException ex) when (ex.Code is 400 or 403 or 406 && batch.Length > 1)
                {
                    foreach (var peer in batch) await LoadBatchAsync([peer]).ConfigureAwait(false);
                    return;
                }
                catch (RpcException ex) when (ex.Code is 400 or 403 or 406)
                { return; }
                foreach (var dialog in response.dialogs.OfType<Dialog>())
                {
                    if (!TryProject(dialog, response.users, response.chats, out var summary, out var inputPeer)) continue;
                    var key = new TelegramPeer(summary.PeerType, summary.PeerId);
                    all[key] = summary;
                    RememberFolderPeer(dialog, response.users, response.chats, summary, inputPeer, dialog.folder_id == 1);
                }
            }
        }

        private TelegramDialogPage PageCustomFolder(IReadOnlyList<TelegramDialogSummary> dialogs, int start,
            TelegramDialogQuery query)
        {
            var page = dialogs.Skip(start).Take(query.Limit).ToArray();
            var next = start + page.Length;
            if (next >= dialogs.Count) return new(page, null);
            var token = Guid.NewGuid().ToString("N");
            _customFolderCursors[token] = new(query.FolderId, dialogs, next, DateTimeOffset.UtcNow.AddMinutes(15));
            _customFolderCursorOrder.Enqueue(token);
            while (_customFolderCursorOrder.Count > 256) _customFolderCursors.Remove(_customFolderCursorOrder.Dequeue());
            return new(page, token);
        }

        private TelegramPeer? FolderKey(InputPeer peer) => peer switch
        {
            InputPeerUser user => new("user", user.user_id),
            InputPeerChat chat => new("chat", chat.chat_id),
            InputPeerChannel channel => new("channel", channel.channel_id),
            InputPeerSelf => new("user", _client.UserId),
            _ => null
        };

        private TelegramFolderRules BuildFolderRules(DialogFilterBase filter)
        {
            var included = filter.IncludePeers.Concat(filter.PinnedPeers).Select(FolderKey).OfType<TelegramPeer>().ToHashSet();
            if (filter is DialogFilter rule)
            {
                return new(included, rule.exclude_peers.Select(FolderKey).OfType<TelegramPeer>().ToHashSet(),
                    rule.flags.HasFlag(DialogFilter.Flags.contacts),
                    rule.flags.HasFlag(DialogFilter.Flags.non_contacts),
                    rule.flags.HasFlag(DialogFilter.Flags.groups),
                    rule.flags.HasFlag(DialogFilter.Flags.broadcasts),
                    rule.flags.HasFlag(DialogFilter.Flags.bots),
                    rule.flags.HasFlag(DialogFilter.Flags.exclude_muted),
                    rule.flags.HasFlag(DialogFilter.Flags.exclude_read),
                    rule.flags.HasFlag(DialogFilter.Flags.exclude_archived));
            }
            return new(included, new HashSet<TelegramPeer>(), false, false, false, false, false, false, false, false);
        }

        private static bool TryProject(Dialog dialog, Dictionary<long, User> users,
            Dictionary<long, ChatBase> chats, out TelegramDialogSummary summary, out InputPeer peer)
        {
            summary = null!;
            peer = null!;
            try
            {
                switch (dialog.peer)
                {
                    case PeerUser userPeer when users.TryGetValue(userPeer.user_id, out var user):
                        summary = new(userPeer.user_id, "user", UserTitle(user), dialog.unread_count)
                        { Username = user.MainUsername };
                        peer = user.ToInputPeer();
                        return true;
                    case PeerChat chatPeer when chats.TryGetValue(chatPeer.chat_id, out var chat) && chat is Chat group:
                        summary = new(chatPeer.chat_id, "chat", group.Title ?? "", dialog.unread_count);
                        peer = group.ToInputPeer();
                        return true;
                    case PeerChannel channelPeer when chats.TryGetValue(channelPeer.channel_id, out var chat) && chat is Channel channel:
                        summary = new(channelPeer.channel_id, "channel", channel.Title ?? "", dialog.unread_count);
                        peer = channel.ToInputPeer();
                        return true;
                    default: return false;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                return false; // The response did not contain a usable internal peer.
            }
        }

        public async Task<TelegramMessagePage> GetHistoryAsync(TelegramHistoryQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryCursor? offset = null;
            if (query.Cursor is not null &&
                (!_historyCursors.TryGetValue(query.Cursor, out offset) ||
                 offset.Peer != query.Peer || offset.MinDate != query.MinDate ||
                 offset.MaxDate != query.MaxDate || offset.ExpiresAt <= DateTimeOffset.UtcNow))
                throw new TelegramPeerUnavailableException();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);

            Messages_MessagesBase response;
            try
            {
                response = await _client.Messages_GetHistory(peer, offset_id: offset?.OffsetId ?? 0,
                    offset_date: offset is null && query.MaxDate is { } maxDate
                        ? maxDate.UtcDateTime.AddSeconds(1) : default,
                    limit: Math.Min(query.Limit + 1, 100)).ConfigureAwait(false);
            }
            catch (RpcException) { throw; }
            cancellationToken.ThrowIfCancellationRequested();

            var ordered = response.Messages.OrderByDescending(message => message.Date)
                .ThenByDescending(message => message.ID).ToArray();
            var raw = ordered.Take(query.Limit).ToArray();
            var results = new List<TelegramMessageSummary>(raw.Length);
            var passedMinimum = false;
            foreach (var message in raw)
            {
                if (message is MessageEmpty) continue;
                if (!MatchesPeer(message.Peer, query.Peer)) throw new TelegramPeerUnavailableException();
                var date = Utc(message.Date);
                if (query.MinDate is { } minimum && date < minimum)
                { passedMinimum = true; break; }
                if (query.MaxDate is { } maximum && date > maximum) continue;
                results.Add(Project(message, date, response));
            }
            if (query.MarkRead && results.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var maxId = results.Max(message => message.Id);
                if (peer is InputPeerChannel channel)
                    await _client.Channels_ReadHistory(new InputChannel(channel.channel_id, channel.access_hash), maxId).ConfigureAwait(false);
                else await _client.Messages_ReadHistory(peer, maxId).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var more = !passedMinimum && raw.Length != 0 &&
                (ordered.Length > query.Limit || raw.Length == query.Limit);
            if (!more) return new(results, null);
            var last = raw[^1];
            if (last.ID <= 0) throw new TelegramPeerUnavailableException();
            var token = Guid.NewGuid().ToString("N");
            _historyCursors[token] = new(query.Peer, last.ID, query.MinDate, query.MaxDate,
                DateTimeOffset.UtcNow.AddMinutes(15));
            _historyCursorOrder.Enqueue(token);
            while (_historyCursorOrder.Count > 256) _historyCursors.Remove(_historyCursorOrder.Dequeue());
            return new(results, token);
        }

        public async Task<TelegramMessageSummary> GetMessageAsync(TelegramGetMessageQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);
            var id = new InputMessageID { id = query.MessageId };
            Messages_MessagesBase response;
            try
            {
                response = peer is InputPeerChannel channel
                    ? await _client.Channels_GetMessages(
                        new InputChannel(channel.channel_id, channel.access_hash), [id]).ConfigureAwait(false)
                    : await _client.Messages_GetMessages([id]).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Message == "MESSAGE_ID_INVALID")
            { throw new TelegramMessageNotFoundException(); }
            cancellationToken.ThrowIfCancellationRequested();

            var message = response.Messages.FirstOrDefault(item => item.ID == query.MessageId &&
                item is not MessageEmpty && MatchesPeer(item.Peer, query.Peer));
            if (message is null) throw new TelegramMessageNotFoundException();
            return Project(message, Utc(message.Date), response);
        }

        public async Task<TelegramDownloadedMedia> DownloadMediaAsync(TelegramDownloadMediaQuery query,
            Stream? output, long maxBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);
            var id = new InputMessageID { id = query.MessageId };
            Messages_MessagesBase response;
            try
            {
                response = peer is InputPeerChannel channel
                    ? await _client.Channels_GetMessages(new InputChannel(channel.channel_id, channel.access_hash), [id])
                        .ConfigureAwait(false)
                    : await _client.Messages_GetMessages([id]).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.Message == "MESSAGE_ID_INVALID")
            { throw new TelegramMessageNotFoundException(); }
            cancellationToken.ThrowIfCancellationRequested();
            var message = response.Messages.FirstOrDefault(item => item.ID == query.MessageId &&
                item is not MessageEmpty && MatchesPeer(item.Peer, query.Peer));
            if (message is not Message content) throw new TelegramMessageNotFoundException();
            if (content.media is null) throw new TelegramMessageNotFoundException();
            if (!DownloadAllowed(content)) throw new TelegramMediaUnavailableException();
            switch (content.media)
            {
                case MessageMediaPhoto { photo: Photo photo, ttl_seconds: 0 }:
                {
                    var size = query.Thumbnail ? photo.sizes.FirstOrDefault() : null;
                    if (query.Thumbnail && size is null) throw new TelegramMediaUnavailableException();
                    var declared = size is null ? photo.sizes.Select(PhotoBytes).DefaultIfEmpty(0).Max() : PhotoBytes(size);
                    if (declared > maxBytes) throw new TelegramMediaTooLargeException();
                    if (output is null) return new("photo", null, "image/jpeg", declared);
                    using var limited = new TelegramLimitedStream(output, maxBytes, cancellationToken);
                    await _client.DownloadFileAsync(photo, limited, size).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new("photo", null, "image/jpeg", limited.BytesWritten);
                }
                case MessageMediaDocument { document: Document document, ttl_seconds: 0 }:
                {
                    var thumb = query.Thumbnail ? document.thumbs?.FirstOrDefault() : null;
                    if (query.Thumbnail && thumb is null) throw new TelegramMediaUnavailableException();
                    if ((thumb is null ? document.size : PhotoBytes(thumb)) > maxBytes)
                        throw new TelegramMediaTooLargeException();
                    var kind = DocumentKind(document);
                    var fileName = document.attributes.OfType<DocumentAttributeFilename>()
                        .FirstOrDefault()?.file_name;
                    if (output is null) return new(kind, fileName, document.mime_type,
                        thumb is null ? document.size : PhotoBytes(thumb));
                    using var limited = new TelegramLimitedStream(output, maxBytes, cancellationToken);
                    var mime = await _client.DownloadFileAsync(document, limited, thumb).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new(kind, fileName, mime ?? document.mime_type, limited.BytesWritten);
                }
                default: throw new TelegramMediaUnavailableException();
            }
        }

        private static int PhotoBytes(PhotoSizeBase size) => size switch
        {
            PhotoSize photo => photo.size,
            PhotoSizeProgressive progressive => progressive.sizes.DefaultIfEmpty(0).Max(),
            PhotoCachedSize cached => cached.bytes?.Length ?? 0,
            PhotoStrippedSize stripped => stripped.bytes?.Length ?? 0,
            _ => 0
        };

        private static string DocumentKind(Document document)
        {
            var attributes = document.attributes;
            if (attributes.OfType<DocumentAttributeSticker>().Any()) return "sticker";
            if (attributes.OfType<DocumentAttributeAnimated>().Any() || document.mime_type == "image/gif") return "gif";
            if (attributes.OfType<DocumentAttributeVideo>().FirstOrDefault() is { } video)
                return video.flags.HasFlag(DocumentAttributeVideo.Flags.round_message) ? "video_note" : "video";
            if (attributes.OfType<DocumentAttributeAudio>().FirstOrDefault() is { } audio)
                return audio.flags.HasFlag(DocumentAttributeAudio.Flags.voice) ? "voice" : "audio";
            return "document";
        }

        public async Task<TelegramDeleteReceipt> DeleteMessageAsync(TelegramDeleteMessageQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);
            // For non-channel chats the delete RPC has no peer argument. Verify the ID first.
            try { await GetMessageAsync(new(query.Peer, query.MessageId), cancellationToken).ConfigureAwait(false); }
            catch (TelegramMessageNotFoundException) { return new(query.MessageId, "not_deleted"); }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var affected = peer is InputPeerChannel channel
                    ? await _client.Channels_DeleteMessages(new InputChannel(channel.channel_id, channel.access_hash),
                        [query.MessageId]).ConfigureAwait(false)
                    : await _client.Messages_DeleteMessages([query.MessageId], query.Revoke).ConfigureAwait(false);
                return new(query.MessageId, TelegramDeleteReceipt.StatusFromPtsCount(affected.pts_count));
            }
            catch (RpcException ex) when (ex.Message == "MESSAGE_ID_INVALID")
            { return new(query.MessageId, "not_deleted"); }
        }

        public async Task<TelegramBulkDeleteReceipt> BulkDeleteMessagesAsync(TelegramBulkDeleteQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);
            return await DeleteBatchesAsync(query, GetBatch, DeleteBatch, cancellationToken).ConfigureAwait(false);

            async Task<Messages_MessagesBase> GetBatch(int[] batch)
            {
                var inputIds = batch.Select(id => (InputMessage)new InputMessageID { id = id }).ToArray();
                return peer is InputPeerChannel channel
                    ? await _client.Channels_GetMessages(
                        new InputChannel(channel.channel_id, channel.access_hash), inputIds).ConfigureAwait(false)
                    : await _client.Messages_GetMessages(inputIds).ConfigureAwait(false);
            }

            async Task<int> DeleteBatch(int[] chunk)
            {
                var affected = peer is InputPeerChannel channel
                    ? await _client.Channels_DeleteMessages(
                        new InputChannel(channel.channel_id, channel.access_hash), chunk).ConfigureAwait(false)
                    : await _client.Messages_DeleteMessages(chunk, query.Revoke).ConfigureAwait(false);
                return affected.pts_count;
            }
        }

        public async Task<TelegramSearchPage> SearchMessagesAsync(TelegramSearchQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SearchCursor? offset = null;
            if (query.Cursor is not null &&
                (!_searchCursors.TryGetValue(query.Cursor, out offset) ||
                 offset.Peer != query.Peer || offset.Query != query.Query ||
                 offset.MinDate != query.MinDate || offset.MaxDate != query.MaxDate ||
                 offset.ExpiresAt <= DateTimeOffset.UtcNow))
                throw new TelegramPeerUnavailableException();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);

            Messages_MessagesBase response;
            try
            {
                response = await _client.Messages_Search(peer, query.Query, null!, // WTelegram encodes null as inputMessagesFilterEmpty.
                    min_date: query.MinDate?.UtcDateTime ?? default,
                    max_date: query.MaxDate?.UtcDateTime ?? default,
                    offset_id: offset?.OffsetId ?? 0, add_offset: 0,
                    limit: Math.Min(query.Limit + 1, 100), max_id: 0, min_id: 0, hash: 0)
                    .ConfigureAwait(false);
            }
            catch (RpcException) { throw; }
            cancellationToken.ThrowIfCancellationRequested();

            var incomplete = response switch
            {
                Messages_MessagesSlice slice => slice.flags.HasFlag(Messages_MessagesSlice.Flags.inexact),
                Messages_ChannelMessages channel => channel.flags.HasFlag(Messages_ChannelMessages.Flags.inexact),
                _ => false
            };
            var ordered = response.Messages.OrderByDescending(message => message.Date)
                .ThenByDescending(message => message.ID).ToArray();
            var raw = ordered.Take(query.Limit).ToArray();
            var results = new List<TelegramMessageSummary>(raw.Length);
            var passedMinimum = false;
            foreach (var message in raw)
            {
                if (message is MessageEmpty) continue;
                if (!MatchesPeer(message.Peer, query.Peer)) throw new TelegramPeerUnavailableException();
                var date = Utc(message.Date);
                if (query.MinDate is { } minimum && date < minimum)
                { passedMinimum = true; break; }
                if (query.MaxDate is { } maximum && date > maximum) continue;
                results.Add(Project(message, date, response));
            }
            var more = !passedMinimum && raw.Length != 0 &&
                (ordered.Length > query.Limit || raw.Length == query.Limit);
            if (!more) return new(results, null, incomplete);
            var last = raw[^1];
            if (last.ID <= 0) throw new TelegramPeerUnavailableException();
            var token = Guid.NewGuid().ToString("N");
            _searchCursors[token] = new(query.Peer, query.Query, last.ID, query.MinDate, query.MaxDate,
                DateTimeOffset.UtcNow.AddMinutes(15));
            _searchCursorOrder.Enqueue(token);
            while (_searchCursorOrder.Count > 256) _searchCursors.Remove(_searchCursorOrder.Dequeue());
            return new(results, token, incomplete);
        }
        public async Task<TelegramSendReceipt> SendMessageAsync(TelegramSendQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var peer = await ResolvePeerAsync(query.Peer, cancellationToken).ConfigureAwait(false);
            var operationId = query.OperationId(_client.UserId);
            var randomId = BitConverter.ToInt64(Convert.FromHexString(operationId), 0);
            if (randomId == 0) randomId = 1;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reply = query.ReplyTo is { } id ? new InputReplyToMessage { reply_to_msg_id = id } : null;
                var updates = query.Checklist is { } checklist
                    ? await _client.Messages_SendMedia(peer, ChecklistMedia(checklist), "", randomId,
                        reply_to: reply).ConfigureAwait(false)
                    : await _client.Messages_SendMessage(peer, query.Text, randomId, reply_to: reply).ConfigureAwait(false);
                var messageId = updates switch
                {
                    UpdateShortSentMessage sent => sent.id,
                    Updates all => all.updates.OfType<UpdateMessageID>().FirstOrDefault(update => update.random_id == randomId)?.id,
                    UpdatesCombined all => all.updates.OfType<UpdateMessageID>().FirstOrDefault(update => update.random_id == randomId)?.id,
                    _ => null
                };
                return new(operationId, messageId, messageId is null ? "OUTCOME_UNKNOWN" : "sent");
            }
            catch (RpcException ex) when (ex.Code == 401)
            { throw new TelegramAuthenticationRequiredException(); }
            // A definite rejection (including Premium requirements) goes through the safe RPC mapper.
            catch (RpcException ex) when (query.Checklist is not null && ex.Code is 400 or 403 or 406 or 420)
            { throw; }
            catch (Exception) { return new(operationId, null, "OUTCOME_UNKNOWN"); }
        }
        private async Task<InputPeer> ResolvePeerAsync(TelegramPeer key, CancellationToken cancellationToken)
        {
            if (_peers.TryGetValue(key, out var peer)) return peer;
            // A new connection has no InputPeer access hashes. Rebuild them from Telegram's
            // dialogs before treating an allowed numeric peer ID as unavailable.
            foreach (var folderId in new[] { 0, 1 })
            {
                string? cursor = null;
                do
                {
                    var page = await ListDialogsAsync(new(99, cursor, folderId), cancellationToken).ConfigureAwait(false);
                    if (_peers.TryGetValue(key, out peer)) return peer;
                    cursor = page.NextCursor;
                } while (cursor is not null);
            }
            if (key.Type == "user")
                await AddContactsAsync(new Dictionary<TelegramPeer, TelegramDialogSummary>(), cancellationToken)
                    .ConfigureAwait(false);
            return _peers.TryGetValue(key, out peer) ? peer : throw new TelegramPeerUnavailableException();
        }
        private static DateTimeOffset Utc(DateTime date)
            => new(DateTime.SpecifyKind(date, DateTimeKind.Utc));

        private static TelegramMessageSummary Project(MessageBase message, DateTimeOffset date,
            Messages_MessagesBase response)
        {
            Dictionary<long, User> users = response switch
            {
                Messages_ChannelMessages channel => channel.users,
                Messages_MessagesSlice slice => slice.users,
                Messages_Messages full => full.users,
                _ => new()
            };
            Dictionary<long, ChatBase> chats = response switch
            {
                Messages_ChannelMessages channel => channel.chats,
                Messages_MessagesSlice slice => slice.chats,
                Messages_Messages full => full.chats,
                _ => new()
            };
            var text = message is Message content ? content.message ?? "" : "";
            TelegramMediaSummary? media = message is Message withMedia ? withMedia.media switch
            {
                null => null,
                MessageMediaPhoto => new("photo", null, null, null),
                MessageMediaDocument documentMedia when documentMedia.document is Document document =>
                    new("document", document.attributes.OfType<DocumentAttributeFilename>()
                        .FirstOrDefault()?.file_name, document.mime_type, document.size),
                MessageMediaDocument => new("document", null, null, null),
                MessageMediaToDo => new("checklist", null, null, null),
                _ => new("other", null, null, null)
            } : null;
            TelegramChecklistSummary? checklist = message is Message { media: MessageMediaToDo todoMedia }
                ? new(todoMedia.todo.title?.text ?? "",
                    todoMedia.todo.list.Select(item => new TelegramChecklistItem(item.id,
                        item.title?.text ?? "", todoMedia.completions?.Any(done => done.id == item.id) == true)).ToArray())
                : null;
            var from = message switch { Message ordinary => ordinary.from_id, MessageService service => service.from_id, _ => null };
            if (from is null && message.Peer is PeerUser && message is Message direct &&
                !direct.flags.HasFlag(Message.Flags.out_)) from = message.Peer;
            if (from is null && message.Peer is PeerChannel) from = message.Peer;
            TelegramMessagePeer? Sender(Peer? peer) => peer switch
            {
                PeerUser user => new("user", user.user_id, users.TryGetValue(user.user_id, out var record)
                    ? string.Join(" ", new[] { record.first_name, record.last_name }.Where(s => !string.IsNullOrWhiteSpace(s))) : null),
                PeerChat chat => new("chat", chat.chat_id, chats.TryGetValue(chat.chat_id, out var record)
                    ? record.Title : null),
                PeerChannel channel => new("channel", channel.channel_id, chats.TryGetValue(channel.channel_id, out var record)
                    ? record.Title : null),
                _ => null
            };
            var forward = message is Message { fwd_from: { } header } ? header : null;
            var forwarded = Sender(forward?.from_id);
            return new(message.ID, date.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), text, media, checklist,
                Sender(from), message switch
                {
                    Message ordinary => ordinary.flags.HasFlag(Message.Flags.out_),
                    MessageService service => service.flags.HasFlag(MessageService.Flags.out_),
                    _ => false
                }, message is Message post ? post.post_author : null,
                forwarded is null ? null : new(forwarded.PeerType, forwarded.PeerId, forward?.from_name ?? forwarded.DisplayName),
                message is MessageService action ? action.action?.GetType().Name : null)
            {
                Indirect = message is not Message regular || forward is not null || regular.via_bot_id != 0 ||
                    regular.via_business_bot_id != 0 || regular.flags.HasFlag(Message.Flags.post)
            };
        }

        private sealed record HistoryCursor(TelegramPeer Peer, int OffsetId,
            DateTimeOffset? MinDate, DateTimeOffset? MaxDate, DateTimeOffset ExpiresAt);
        private sealed record SearchCursor(TelegramPeer Peer, string Query, int OffsetId,
            DateTimeOffset? MinDate, DateTimeOffset? MaxDate, DateTimeOffset ExpiresAt);
        private sealed record DialogCursor(DateTime Date, int TopMessage, InputPeer Peer, int FolderId,
            int Seen, DateTimeOffset ExpiresAt);
        private sealed record CustomFolderCursor(int FolderId, IReadOnlyList<TelegramDialogSummary> Dialogs,
            int NextIndex, DateTimeOffset ExpiresAt);

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }
}

public sealed class TelegramAuthenticationRequiredException : Exception
{
    public TelegramAuthenticationRequiredException() : base("Telegram authentication required.") { }
}
