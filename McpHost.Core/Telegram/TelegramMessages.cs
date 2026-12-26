using System.Security.Cryptography;
using System.Text.Json;

namespace McpHost.Core.Telegram;

public sealed record TelegramPeer(string Type, long Id);
public sealed record TelegramHistoryQuery(TelegramPeer Peer, int Limit, string? Cursor,
    DateTimeOffset? MinDate, DateTimeOffset? MaxDate, bool MarkRead = false);
public sealed record TelegramChecklistDraft(string Title, IReadOnlyList<string> Items, bool OthersCanAppend,
    bool OthersCanComplete);
public sealed record TelegramSendQuery(TelegramPeer Peer, string Text, int? ReplyTo, string IdempotencyKey,
    TelegramChecklistDraft? Checklist = null, string? ClientId = null)
{
    public string OperationId(long accountId) => Convert.ToHexString(SHA256.HashData(
        Checklist is not null ? JsonSerializer.SerializeToUtf8Bytes(new
        {
            account_id = accountId, client_id = ClientId, peer_type = Peer.Type, peer_id = Peer.Id,
            idempotency_key = IdempotencyKey, reply_to = ReplyTo, checklist = Checklist
        }) : JsonSerializer.SerializeToUtf8Bytes(new
        {
            account_id = accountId,
            peer_type = Peer.Type,
            peer_id = Peer.Id,
            idempotency_key = IdempotencyKey,
            reply_to = ReplyTo,
            text = Text
        })));
}
public sealed record TelegramSendReceipt(string OperationId, int? MessageId, string Status);
public sealed record TelegramGetMessageQuery(TelegramPeer Peer, int MessageId);
public sealed record TelegramDownloadMediaQuery(TelegramPeer Peer, int MessageId, bool Thumbnail);
public sealed record TelegramDownloadedMedia(string Kind, string? FileName, string? MimeType, long Size);
public sealed record TelegramDeleteMessageQuery(TelegramPeer Peer, int MessageId, bool Revoke);
public sealed record TelegramDeleteReceipt(int MessageId, string Status)
{
    public static string StatusFromPtsCount(int ptsCount) => ptsCount == 0 ? "not_deleted" : "deleted";
}
public sealed record TelegramBulkDeleteQuery(TelegramPeer Peer, IReadOnlyList<int> MessageIds, bool Revoke);
public sealed record TelegramBulkDeleteReceipt(string Status, IReadOnlyList<int> DeletedMessageIds,
    IReadOnlyList<int> UncertainMessageIds, IReadOnlyList<int> NotAttemptedMessageIds,
    IReadOnlyList<int>? NotDeletedMessageIds = null);
public sealed record TelegramSearchQuery(TelegramPeer Peer, string Query, int Limit, string? Cursor,
    DateTimeOffset? MinDate, DateTimeOffset? MaxDate);
public sealed record TelegramMediaSummary(string Kind, string? FileName, string? MimeType, long? Size);
public sealed record TelegramChecklistItem(int Id, string Text, bool Completed);
public sealed record TelegramChecklistSummary(string Title, IReadOnlyList<TelegramChecklistItem> Items);
public sealed record TelegramMessagePeer(string PeerType, long PeerId, string? DisplayName);
public sealed record TelegramForwardedPeer(string PeerType, long PeerId, string? Name);
public sealed record TelegramMessageSummary(int Id, string Date, string Text, TelegramMediaSummary? Media,
    TelegramChecklistSummary? Checklist = null, TelegramMessagePeer? Sender = null,
    bool Outgoing = false, string? PostAuthor = null, TelegramForwardedPeer? ForwardedFrom = null,
    string? ServiceAction = null)
{
    // Hidden forwards have no ForwardedFrom peer. They are still indirect content.
    [System.Text.Json.Serialization.JsonIgnore] public bool Indirect { get; init; }
}
public sealed record TelegramMessagePage(IReadOnlyList<TelegramMessageSummary> Messages, string? NextCursor);
public sealed record TelegramSearchPage(IReadOnlyList<TelegramMessageSummary> Messages, string? NextCursor,
    bool Incomplete);
