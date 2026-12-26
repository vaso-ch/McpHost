using System.Globalization;
using System.Runtime.InteropServices;

namespace McpHost.Core.Outlook;

public sealed class OutlookComBackend(OutlookStaDispatcher dispatcher, OutlookMessageListStore lists)
{
    private const string Received = "urn:schemas:httpmail:datereceived";
    private const string Subject = "urn:schemas:httpmail:subject";
    private const string Body = "urn:schemas:httpmail:textdescription";
    private const string Sender = "urn:schemas:httpmail:fromemail";
    private const string HasAttach = "http://schemas.microsoft.com/mapi/proptag/0x0E1B000B";

    public Task<OutlookListInfo> SearchAsync(string owner, OutlookSearchQuery query, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync(() =>
        {
            var filter = BuildFilter(query, DateTimeOffset.UtcNow);
            object? app = null, session = null;
            try
            {
                app = OutlookStaDispatcher.GetRunningOutlook();
                session = ((dynamic)app).Session;
                return lists.Create(owner, query, Scan(session, query, filter, cancellationToken));
            }
            finally { OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app); }
        }, cancellationToken);

    public Task<OutlookRefreshResult> RefreshAsync(string owner, string listId, string mode, int pageSize,
        CancellationToken cancellationToken) => dispatcher.InvokeAsync(() =>
    {
        var snapshot = lists.RefreshSnapshot(owner, listId);
        var query = snapshot.Query;
        if (mode == "new" && snapshot.Watermark is { } watermark)
        {
            var overlap = watermark.AddDays(-1);
            query = query with { DateFrom = query.DateFrom is { } original && original > overlap ? original : overlap };
        }
        var filter = BuildFilter(query, DateTimeOffset.UtcNow);
        object? app = null, session = null;
        try
        {
            app = OutlookStaDispatcher.GetRunningOutlook();
            session = ((dynamic)app).Session;
            return lists.Refresh(owner, listId, mode, Scan(session, query, filter, cancellationToken), pageSize);
        }
        finally { OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app); }
    }, cancellationToken);

    public Task<object> GetMessageAsync(OutlookMessageRef reference, string bodyMode, int maxChars, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<object>(() =>
        {
            object? app = null, session = null, item = null, parent = null;
            try
            {
                app = OutlookStaDispatcher.GetRunningOutlook();
                session = ((dynamic)app).Session;
                item = ((dynamic)session).GetItemFromID(reference.EntryId, reference.StoreId);
                dynamic mail = item;
                parent = mail.Parent;
                if ((string)((dynamic)parent).EntryID != reference.FolderId ||
                    !string.Equals((string)mail.MessageClass, reference.MessageClass, StringComparison.Ordinal))
                    throw new OutlookComException("OBJECT_CHANGED", "Message identity changed; search for it again.");
                if (bodyMode == "html") throw new OutlookComException("SEARCH_SCOPE_INVALID", "HTML sanitization is not available; request plain text.");
                var body = bodyMode == "none" ? null : (string)mail.Body;
                var truncated = body is not null && body.Length > maxChars;
                if (truncated) body = body![..maxChars];
                var actual = new OutlookMessageRef(reference.StoreId, reference.EntryId, reference.FolderId,
                    (string)mail.MessageClass, new DateTimeOffset((DateTime)mail.LastModificationTime),
                    reference.InternetMessageId, reference.ConversationId);
                return new { reference = actual, subject = (string)mail.Subject,
                    sender = (string)mail.SenderEmailAddress, receivedTime = (DateTime)mail.ReceivedTime,
                    body, bodyMode, truncated };
            }
            finally
            {
                OutlookStaDispatcher.Release(parent); OutlookStaDispatcher.Release(item);
                OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app);
            }
        }, cancellationToken);

    public Task<object> ListAttachmentsAsync(OutlookMessageRef reference, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<object>(() =>
        {
            object? app = null, session = null, item = null, parent = null, attachments = null;
            try
            {
                app = OutlookStaDispatcher.GetRunningOutlook();
                session = ((dynamic)app).Session;
                item = ((dynamic)session).GetItemFromID(reference.EntryId, reference.StoreId);
                parent = ((dynamic)item).Parent;
                if ((string)((dynamic)parent).EntryID != reference.FolderId ||
                    !string.Equals((string)((dynamic)item).MessageClass, reference.MessageClass, StringComparison.Ordinal))
                    throw new OutlookComException("OBJECT_CHANGED", "Message identity changed; search for it again.");
                attachments = ((dynamic)item).Attachments;
                var result = new List<object>();
                for (var index = 1; index <= (int)((dynamic)attachments).Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    object? attachment = null;
                    try
                    {
                        attachment = ((dynamic)attachments).Item(index);
                        result.Add(new { attachmentId = index.ToString(CultureInfo.InvariantCulture),
                            fileName = (string)((dynamic)attachment).FileName,
                            size = (int)((dynamic)attachment).Size,
                            type = (int)((dynamic)attachment).Type });
                    }
                    finally { OutlookStaDispatcher.Release(attachment); }
                }
                return new { reference, attachments = result };
            }
            finally
            {
                OutlookStaDispatcher.Release(attachments); OutlookStaDispatcher.Release(parent);
                OutlookStaDispatcher.Release(item); OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app);
            }
        }, cancellationToken);

    public Task<object> ProfileMapAsync(CancellationToken cancellationToken) => dispatcher.InvokeAsync<object>(() =>
    {
        object? app = null, session = null, stores = null;
        try
        {
            app = OutlookStaDispatcher.GetRunningOutlook();
            session = ((dynamic)app).Session;
            stores = ((dynamic)session).Stores;
            var result = new List<object>();
            int count = ((dynamic)stores).Count;
            for (var i = 1; i <= count; i++)
            {
                object? store = null, root = null;
                try
                {
                    store = ((dynamic)stores).Item(i);
                    root = ((dynamic)store).GetRootFolder();
                    result.Add(new { storeId = (string)((dynamic)store).StoreID,
                        displayName = (string)((dynamic)store).DisplayName,
                        rootFolderId = (string)((dynamic)root).EntryID });
                }
                finally { OutlookStaDispatcher.Release(root); OutlookStaDispatcher.Release(store); }
            }
            return new { stores = result };
        }
        finally { OutlookStaDispatcher.Release(stores); OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app); }
    }, cancellationToken);

    public Task<object> ListFoldersAsync(string storeId, string? parentFolderId, int depth, int offset, int pageSize,
        CancellationToken cancellationToken) => dispatcher.InvokeAsync<object>(() =>
    {
        object? app = null, session = null, folder = null, stores = null;
        try
        {
            app = OutlookStaDispatcher.GetRunningOutlook();
            session = ((dynamic)app).Session;
            if (parentFolderId is not null) folder = ((dynamic)session).GetFolderFromID(parentFolderId, storeId);
            else
            {
                stores = ((dynamic)session).Stores;
                for (var i = 1; i <= (int)((dynamic)stores).Count; i++)
                {
                    object? candidate = null;
                    try
                    {
                        candidate = ((dynamic)stores).Item(i);
                        if ((string)((dynamic)candidate).StoreID == storeId)
                        { folder = ((dynamic)candidate).GetRootFolder(); break; }
                    }
                    finally { OutlookStaDispatcher.Release(candidate); }
                }
            }
            if (folder is null) throw new OutlookComException("OBJECT_NOT_FOUND", "The Outlook store was not found; refresh the profile map.");
            var rows = new List<object>();
            Visit(folder, 0);
            var page = rows.Skip(offset).Take(pageSize).ToArray();
            return new { storeId, folders = page, nextCursor = offset + page.Length < rows.Count
                ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes((offset + page.Length).ToString(CultureInfo.InvariantCulture))) : null };

            void Visit(object parent, int level)
            {
                if (level >= depth || rows.Count >= 10_000) return;
                object? folders = null;
                try
                {
                    folders = ((dynamic)parent).Folders;
                    var count = (int)((dynamic)folders).Count;
                    for (var i = 1; i <= count && rows.Count < 10_000; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        object? child = null;
                        try
                        {
                            child = ((dynamic)folders).Item(i);
                            rows.Add(new { folderId = (string)((dynamic)child).EntryID, storeId,
                                parentFolderId = (string)((dynamic)parent).EntryID,
                                name = (string)((dynamic)child).Name, level = level + 1 });
                            Visit(child, level + 1);
                        }
                        finally { OutlookStaDispatcher.Release(child); }
                    }
                }
                finally { OutlookStaDispatcher.Release(folders); }
            }
        }
        finally
        {
            OutlookStaDispatcher.Release(stores); OutlookStaDispatcher.Release(folder);
            OutlookStaDispatcher.Release(session); OutlookStaDispatcher.Release(app);
        }
    }, cancellationToken);

    public static string BuildFilter(OutlookSearchQuery query, DateTimeOffset now)
    {
        if (query.TextMode is not ("phrase" or "contains") || query.OrderBy != "receivedTime desc" ||
            query.IncludeSubfolders || query.To is not null || query.Cc is not null ||
            query.Categories.Length != 0 || query.Importance is not null || query.FlagStatus is not null ||
            query.ConversationId is not null || query.TextFields.Except(["subject", "body", "sender"]).Any())
            throw new OutlookComException("SEARCH_SCOPE_INVALID", "This filter cannot be applied safely; narrow the search.");
        var from = query.DateFrom ?? (query.AllDates ? null : now.AddDays(-90));
        if (from is not null && query.DateTo is not null && from > query.DateTo)
            throw new OutlookComException("SEARCH_SCOPE_INVALID", "dateFrom exceeds dateTo.");
        var filters = new List<string>();
        if (from is not null) filters.Add($"{Prop(Received)} >= {Literal(from.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))}");
        if (query.DateTo is not null) filters.Add($"{Prop(Received)} <= {Literal(query.DateTo.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))}");
        if (query.Unread is not null) filters.Add($"{Prop("urn:schemas:httpmail:read")} = {(query.Unread.Value ? "false" : "true")}");
        if (query.HasAttachments is not null) filters.Add($"{Prop(HasAttach)} = {(query.HasAttachments.Value ? "true" : "false")}");
        if (query.Subject is not null) filters.Add($"{Prop(Subject)} ci_phrasematch {Literal(query.Subject)}");
        if (query.From is not null) filters.Add($"{Prop(Sender)} ci_phrasematch {Literal(query.From)}");
        if (query.Text is not null)
        {
            if (query.TextMode == "contains")
                throw new OutlookComException("SEARCH_INDEX_UNAVAILABLE", "Substring search is unavailable without scanning message bodies; use phrase mode.");
            var fields = query.TextFields.Length == 0 ? new[] { "subject", "body" } : query.TextFields;
            var clauses = fields.Select(field => $"{Prop(field switch { "subject" => Subject, "body" => Body, _ => Sender })} ci_phrasematch {Literal(query.Text)}");
            filters.Add("(" + string.Join(" OR ", clauses) + ")");
        }
        return filters.Count == 0 ? "" : "@SQL=" + string.Join(" AND ", filters);
    }

    private static string Prop(string name) => "\"" + name + "\"";
    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal) + "'";

    private static IEnumerable<OutlookMessageRow> Scan(object session, OutlookSearchQuery query, string filter, CancellationToken cancellationToken)
    {
        var cursors = new List<Cursor>();
        try
        {
            var ids = query.FolderIds.Length == 0 ? new string?[] { null } : query.FolderIds.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? folder = id is null ? ((dynamic)session).GetDefaultFolder(6) : ((dynamic)session).GetFolderFromID(id);
                object? table = null;
                try
                {
                    table = ((dynamic)folder).GetTable(filter, 0);
                    object? columns = null;
                    try
                    {
                        columns = ((dynamic)table).Columns;
                        ((dynamic)columns).RemoveAll();
                        foreach (var name in new[] { "EntryID", "ReceivedTime", "LastModificationTime", "MessageClass", "Subject", "SenderName" })
                            ((dynamic)columns).Add(name);
                        foreach (var name in new[] { "UnRead", "HasAttachment", "Importance", "FlagStatus", "Categories", "ConversationID" })
                            try { ((dynamic)columns).Add(name); } catch (COMException) { }
                    }
                    finally { OutlookStaDispatcher.Release(columns); }
                    ((dynamic)table).Sort("[ReceivedTime]", true);
                    cursors.Add(new Cursor(folder!, table!));
                    folder = null; table = null;
                }
                finally { OutlookStaDispatcher.Release(table); OutlookStaDispatcher.Release(folder); }
            }
            var queue = new PriorityQueue<int, (long, string)>();
            for (var i = 0; i < cursors.Count; i++)
                if (cursors[i].Advance() is { } first) queue.Enqueue(i, Priority(first));
            while (queue.TryDequeue(out var index, out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cursor = cursors[index];
                var current = cursor.Current!;
                yield return current;
                if (cursor.Advance() is { } next) queue.Enqueue(index, Priority(next));
            }
        }
        finally { foreach (var cursor in cursors) cursor.Dispose(); }
    }

    private static (long, string) Priority(OutlookMessageRow row) => (-row.ReceivedTime.UtcTicks, row.RowKey);

    private sealed class Cursor(object folder, object table) : IDisposable
    {
        public OutlookMessageRow? Current { get; private set; }
        public OutlookMessageRow? Advance()
        {
            if (((dynamic)table).EndOfTable) return Current = null;
            object? row = null;
            try
            {
                row = ((dynamic)table).GetNextRow();
                var entryId = Convert.ToString(((dynamic)row)["EntryID"], CultureInfo.InvariantCulture) ?? "";
                var storeId = (string)((dynamic)folder).StoreID;
                var folderId = (string)((dynamic)folder).EntryID;
                var received = new DateTimeOffset((DateTime)((dynamic)row)["ReceivedTime"]);
                var modified = new DateTimeOffset((DateTime)((dynamic)row)["LastModificationTime"]);
                var reference = new OutlookMessageRef(storeId, entryId, folderId,
                    Convert.ToString(((dynamic)row)["MessageClass"], CultureInfo.InvariantCulture) ?? "", modified);
                return Current = new(storeId + ":" + entryId, reference, received,
                    Read(row, "SenderName"), Read(row, "Subject"), "", ReadBool(row, "UnRead"),
                    ReadBool(row, "HasAttachment"), ReadInt(row, "Importance"), ReadInt(row, "FlagStatus"),
                    Read(row, "Categories").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    Read(row, "ConversationID"));
            }
            finally { OutlookStaDispatcher.Release(row); }
        }
        private static string Read(object row, string name)
        {
            try { return Convert.ToString(((dynamic)row)[name], CultureInfo.InvariantCulture) ?? ""; }
            catch (COMException) { return ""; }
        }
        private static bool ReadBool(object row, string name) => bool.TryParse(Read(row, name), out var value) && value;
        private static int ReadInt(object row, string name) => int.TryParse(Read(row, name), out var value) ? value : 0;
        public void Dispose() { OutlookStaDispatcher.Release(table); OutlookStaDispatcher.Release(folder); }
    }
}

public sealed class OutlookComException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
