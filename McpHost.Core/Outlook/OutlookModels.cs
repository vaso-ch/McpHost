using System.Text.Json.Serialization;

namespace McpHost.Core.Outlook;

public sealed record OutlookMessageRef(
    string StoreId, string EntryId, string FolderId, string MessageClass,
    DateTimeOffset LastModificationTime, string? InternetMessageId = null, string? ConversationId = null);

public sealed record OutlookMessageRow(
    string RowKey, OutlookMessageRef Reference, DateTimeOffset ReceivedTime,
    string Sender, string Subject, string Preview, bool Unread, bool HasAttachments,
    int Importance, int FlagStatus, string[] Categories, string? ConversationId);

public sealed record OutlookSearchQuery(
    string[] FolderIds, bool IncludeSubfolders, string? Text, string[] TextFields,
    string TextMode, string? From, string? To, string? Cc, string? Subject,
    DateTimeOffset? DateFrom, DateTimeOffset? DateTo, bool? Unread,
    bool? HasAttachments, string[] Categories, int? Importance, int? FlagStatus,
    string? ConversationId, string OrderBy, string? ListName, int PageSize,
    int MaxItems, bool AllDates);

public sealed record OutlookListOptions
{
    public TimeSpan ColdAfter { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan ExpiresAfter { get; init; } = TimeSpan.FromHours(5);
    public int StoragePageSize { get; init; } = 100;
    public int MaxLists { get; init; } = 32;
    public long MaxStorageBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxItems { get; init; } = 100_000;
}

public sealed record OutlookListInfo(
    string ListId, string Name, string QueryDescription, int Count, string Status,
    string StorageState, DateTimeOffset CreatedAt, DateTimeOffset LastAccessAt,
    DateTimeOffset LastRefreshAt, DateTimeOffset ExpiresAt, long StorageBytes,
    bool Partial, int ListRevision);

public sealed record OutlookListPage(
    string ListId, int ListRevision, int Offset, OutlookMessageRow[] Items,
    string? PreviousCursor, string? NextCursor, bool CursorStale, string CurrentCursor);

public sealed record OutlookRefreshSnapshot(OutlookSearchQuery Query, DateTimeOffset? Watermark);

public sealed record OutlookRefreshResult(OutlookListInfo List, int AddedCount, int UpdatedCount,
    int RemovedCount, OutlookMessageRow[] AddedItems);

public enum OutlookListError
{
    None, NotFound, Expired, RevisionChanged, StorageLimit, InvalidCursor, ResultLimit
}

public sealed class OutlookListException(OutlookListError code) : Exception(code.ToString())
{
    public OutlookListError Code { get; } = code;
}
