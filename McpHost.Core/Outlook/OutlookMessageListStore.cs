using System.Text;
using System.Text.Json;

namespace McpHost.Core.Outlook;

// One immutable JSON-lines file per storage page. No row index or COM reference is retained in memory.
public sealed class OutlookMessageListStore : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _lists = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly OutlookListOptions _options;
    private readonly TimeProvider _time;
    private bool _disposed;

    public OutlookMessageListStore(string root, OutlookListOptions? options = null, TimeProvider? time = null)
    {
        _root = Path.GetFullPath(root);
        _options = options ?? new();
        _time = time ?? TimeProvider.System;
        if (_options.StoragePageSize is < 1 or > 1000 || _options.MaxLists < 1 ||
            _options.MaxStorageBytes < 1024 || _options.MaxItems < 1 ||
            _options.ColdAfter <= TimeSpan.Zero || _options.ExpiresAfter <= _options.ColdAfter)
            throw new ArgumentOutOfRangeException(nameof(options));
        Directory.CreateDirectory(_root);
        foreach (var directory in Directory.EnumerateDirectories(_root, "outlook-list-*"))
        {
            if (_time.GetUtcNow() - Directory.GetLastWriteTimeUtc(directory) > _options.ExpiresAfter)
                Directory.Delete(directory, true);
        }
    }

    public OutlookListInfo Create(string owner, OutlookSearchQuery query, IEnumerable<OutlookMessageRow> rows)
    {
        lock (_gate)
        {
            EnsureOpen();
            Sweep();
            if (_lists.Count >= _options.MaxLists) throw new OutlookListException(OutlookListError.StorageLimit);
            var now = _time.GetUtcNow();
            var id = Guid.NewGuid().ToString("N");
            var directory = Path.Combine(_root, "outlook-list-" + id);
            Directory.CreateDirectory(directory);
            var entry = new Entry(id, owner, query, directory, now);
            try
            {
                WriteRows(entry, rows);
                _lists.Add(id, entry);
                return Info(entry);
            }
            catch
            {
                Directory.Delete(directory, true);
                throw;
            }
        }
    }

    public OutlookRefreshSnapshot RefreshSnapshot(string owner, string id)
    {
        lock (_gate)
        {
            var entry = Get(owner, id);
            return new(entry.Query, entry.Watermark);
        }
    }

    public OutlookRefreshResult Refresh(string owner, string id, string mode, IEnumerable<OutlookMessageRow> rows, int pageSize)
    {
        if (mode is not ("new" or "reconcile") || pageSize is < 1 or > 500)
            throw new ArgumentException("Invalid refresh mode or page size.");
        lock (_gate)
        {
            var old = Get(owner, id);
            var previous = ReadRows(old).ToDictionary(row => row.RowKey,
                row => row.Reference.LastModificationTime, StringComparer.Ordinal);
            var incoming = new Dictionary<string, OutlookMessageRow>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!incoming.TryGetValue(row.RowKey, out var existing) ||
                    row.Reference.LastModificationTime >= existing.Reference.LastModificationTime)
                    incoming[row.RowKey] = row;
                if (incoming.Count > Math.Min(old.Query.MaxItems, _options.MaxItems))
                    throw new OutlookListException(OutlookListError.ResultLimit);
            }

            var added = incoming.Values.Where(row => !previous.ContainsKey(row.RowKey)).ToArray();
            if (mode == "new" && previous.Count + added.Length > Math.Min(old.Query.MaxItems, _options.MaxItems))
                throw new OutlookListException(OutlookListError.ResultLimit);
            var updated = incoming.Values.Count(row => previous.TryGetValue(row.RowKey, out var version) &&
                version != row.Reference.LastModificationTime);
            var removed = mode == "reconcile" ? previous.Keys.Count(key => !incoming.ContainsKey(key)) : 0;
            var stage = new Entry(id, owner, old.Query,
                Path.Combine(_root, "outlook-list-" + Guid.NewGuid().ToString("N")), _time.GetUtcNow())
            {
                Name = old.Name, CreatedAt = old.CreatedAt, Revision = old.Revision + 1,
                LastRefreshAt = _time.GetUtcNow(), Partial = mode == "new" && old.Partial
            };
            Directory.CreateDirectory(stage.Directory);
            try
            {
                var incomingSorted = incoming.Values.OrderByDescending(row => row.ReceivedTime)
                    .ThenBy(row => row.RowKey, StringComparer.Ordinal);
                var final = mode == "reconcile" ? incomingSorted : Merge(
                    ReadRows(old).Where(row => !incoming.ContainsKey(row.RowKey)), incomingSorted);
                WriteRows(stage, final);
                _lists[id] = stage;
                Directory.Delete(old.Directory, true);
                return new(Info(stage), added.Length, updated, removed,
                    added.OrderByDescending(row => row.ReceivedTime).ThenBy(row => row.RowKey, StringComparer.Ordinal)
                        .Take(pageSize).ToArray());
            }
            catch
            {
                if (ReferenceEquals(_lists.GetValueOrDefault(id), stage)) _lists[id] = old;
                if (Directory.Exists(stage.Directory)) Directory.Delete(stage.Directory, true);
                throw;
            }
        }
    }

    private void WriteRows(Entry entry, IEnumerable<OutlookMessageRow> rows)
    {
        StreamWriter? writer = null;
        try
        {
            foreach (var row in rows)
            {
                if (entry.Count >= Math.Min(entry.Query.MaxItems, _options.MaxItems))
                {
                    entry.Partial = true;
                    break;
                }
                if (entry.Count % _options.StoragePageSize == 0)
                {
                    writer?.Dispose();
                    writer = new StreamWriter(new FileStream(PagePath(entry, entry.Count / _options.StoragePageSize),
                        FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024), new UTF8Encoding(false));
                }
                var line = JsonSerializer.Serialize(row);
                var size = Encoding.UTF8.GetByteCount(line) + 1;
                if (StorageBytes() + entry.StorageBytes + size > _options.MaxStorageBytes)
                    throw new OutlookListException(OutlookListError.StorageLimit);
                writer!.WriteLine(line);
                entry.StorageBytes += size;
                entry.Count++;
                if (entry.Watermark is null || row.ReceivedTime > entry.Watermark)
                    entry.Watermark = row.ReceivedTime;
            }
        }
        finally { writer?.Dispose(); }
        entry.Status = entry.Partial ? "partial" : "ready";
    }

    private IEnumerable<OutlookMessageRow> ReadRows(Entry entry)
    {
        for (var page = 0; page * _options.StoragePageSize < entry.Count; page++)
        {
            using var reader = new StreamReader(PagePath(entry, page));
            while (reader.ReadLine() is { } line)
                yield return JsonSerializer.Deserialize<OutlookMessageRow>(line)!;
        }
    }

    private static IEnumerable<OutlookMessageRow> Merge(IEnumerable<OutlookMessageRow> oldRows,
        IEnumerable<OutlookMessageRow> newRows)
    {
        using var old = oldRows.GetEnumerator();
        using var newer = newRows.GetEnumerator();
        var hasOld = old.MoveNext();
        var hasNew = newer.MoveNext();
        while (hasOld || hasNew)
        {
            if (!hasNew || hasOld && Compare(old.Current, newer.Current) <= 0)
            {
                yield return old.Current;
                hasOld = old.MoveNext();
            }
            else
            {
                yield return newer.Current;
                hasNew = newer.MoveNext();
            }
        }
    }

    private static int Compare(OutlookMessageRow a, OutlookMessageRow b)
    {
        var date = b.ReceivedTime.CompareTo(a.ReceivedTime);
        return date != 0 ? date : string.CompareOrdinal(a.RowKey, b.RowKey);
    }

    public OutlookListInfo[] List(string owner, string? state = null)
    {
        lock (_gate)
        {
            EnsureOpen(); Sweep();
            return _lists.Values.Where(e => e.Owner == owner && (state is null || e.Status == state || e.StorageState == state))
                .Select(Touch).Select(Info).OrderByDescending(e => e.CreatedAt).ToArray();
        }
    }

    public OutlookListInfo Rename(string owner, string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new ArgumentException("Invalid list name", nameof(name));
        lock (_gate) { var entry = Get(owner, id); entry.Name = name.Trim(); return Info(entry); }
    }

    public OutlookListPage Page(string owner, string id, int offset, int size, string? cursor = null)
    {
        lock (_gate)
        {
            var entry = Get(owner, id);
            var cursorStale = false;
            if (cursor is not null)
            {
                var decoded = DecodeCursor(cursor);
                if (decoded is null || decoded.Value.Id != id || decoded.Value.Offset < 0)
                    throw new OutlookListException(OutlookListError.InvalidCursor);
                if (decoded.Value.Revision != entry.Revision)
                    cursorStale = true;
                offset = Math.Min(decoded.Value.Offset, entry.Count);
            }
            if (offset < 0 || size is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(offset));
            var end = Math.Min((long)offset + size, entry.Count);
            var result = new List<OutlookMessageRow>((int)Math.Max(0, end - offset));
            var firstPage = offset / _options.StoragePageSize;
            var lastPage = (int)((end - 1) / _options.StoragePageSize);
            for (var pageIndex = firstPage; pageIndex <= lastPage && end > offset; pageIndex++)
            {
                var localStart = Math.Max(0, offset - pageIndex * _options.StoragePageSize);
                var take = Math.Min(_options.StoragePageSize - localStart, (int)(end - offset) - result.Count);
                using var reader = new StreamReader(PagePath(entry, pageIndex));
                for (var i = 0; i < localStart; i++) reader.ReadLine();
                for (var i = 0; i < take; i++)
                    result.Add(JsonSerializer.Deserialize<OutlookMessageRow>(reader.ReadLine()!)!);
            }
            var previous = offset > 0 ? EncodeCursor(id, entry.Revision, Math.Max(0, offset - size)) : null;
            var next = end < entry.Count ? EncodeCursor(id, entry.Revision, (int)end) : null;
            return new(id, entry.Revision, offset, result.ToArray(), previous, next, cursorStale,
                EncodeCursor(id, entry.Revision, offset));
        }
    }

    public OutlookMessageRow Item(string owner, string id, int index)
    {
        var page = Page(owner, id, index, 1);
        if (page.Items.Length == 0) throw new OutlookListException(OutlookListError.NotFound);
        return page.Items[0];
    }

    public bool Close(string owner, string id)
    {
        lock (_gate)
        {
            EnsureOpen(); Sweep();
            if (!_lists.TryGetValue(id, out var entry) || entry.Owner != owner) return false;
            _lists.Remove(id);
            Directory.Delete(entry.Directory, true);
            return true;
        }
    }

    public void Sweep()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var entry in _lists.Values.ToArray())
            {
                if (now - entry.LastAccessAt >= _options.ExpiresAfter)
                {
                    _lists.Remove(entry.Id);
                    Directory.Delete(entry.Directory, true);
                }
                else if (now - entry.LastAccessAt >= _options.ColdAfter) entry.StorageState = "cold";
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _lists.Values) Directory.Delete(entry.Directory, true);
            _lists.Clear();
        }
    }

    private Entry Get(string owner, string id)
    {
        EnsureOpen();
        if (_lists.TryGetValue(id, out var old) && old.Owner == owner &&
            _time.GetUtcNow() - old.LastAccessAt >= _options.ExpiresAfter)
        {
            _lists.Remove(id);
            Directory.Delete(old.Directory, true);
            throw new OutlookListException(OutlookListError.Expired);
        }
        Sweep();
        if (!_lists.TryGetValue(id, out var entry) || entry.Owner != owner)
            throw new OutlookListException(OutlookListError.NotFound);
        return Touch(entry);
    }
    private Entry Touch(Entry entry) { entry.LastAccessAt = _time.GetUtcNow(); entry.StorageState = "hot"; return entry; }
    private OutlookListInfo Info(Entry entry) => new(entry.Id, entry.Name, entry.QueryDescription,
        entry.Count, entry.Status, entry.StorageState, entry.CreatedAt, entry.LastAccessAt,
        entry.LastRefreshAt, entry.LastAccessAt + _options.ExpiresAfter, entry.StorageBytes, entry.Partial, entry.Revision);
    private long StorageBytes() => _lists.Values.Sum(e => e.StorageBytes);
    private static string PagePath(Entry entry, int index) => Path.Combine(entry.Directory, index.ToString("D8") + ".jsonl");
    private static string EncodeCursor(string id, int revision, int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{id}:{revision}:{offset}"));
    private static (string Id, int Revision, int Offset)? DecodeCursor(string cursor)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':');
            return parts.Length == 3 && int.TryParse(parts[1], out var revision) && int.TryParse(parts[2], out var offset)
                && EncodeCursor(parts[0], revision, offset) == cursor ? (parts[0], revision, offset) : null;
        }
        catch (FormatException) { return null; }
    }
    private void EnsureOpen() { if (_disposed) throw new ObjectDisposedException(nameof(OutlookMessageListStore)); }

    private sealed class Entry(string id, string owner, OutlookSearchQuery query, string directory, DateTimeOffset now)
    {
        public string Id { get; } = id;
        public string Owner { get; } = owner;
        public string Directory { get; } = directory;
        public OutlookSearchQuery Query { get; } = query;
        public string Name { get; set; } = query.ListName ?? "Outlook search";
        public string QueryDescription { get; } = query.Text ?? query.Subject ?? "Messages";
        public int Count { get; set; }
        public string Status { get; set; } = "building";
        public string StorageState { get; set; } = "hot";
        public DateTimeOffset CreatedAt { get; set; } = now;
        public DateTimeOffset LastAccessAt { get; set; } = now;
        public DateTimeOffset LastRefreshAt { get; set; } = now;
        public DateTimeOffset? Watermark { get; set; }
        public long StorageBytes { get; set; }
        public bool Partial { get; set; }
        public int Revision { get; set; } = 1;
    }
}
