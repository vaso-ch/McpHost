using System.Collections.Concurrent;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Word;

internal sealed record WordSearchOptions(string Query, bool MatchCase, bool WholeWord, bool Wildcards, int MaxItems);
internal sealed record WordListInfo(string ListId, string DocumentId, string Name, int Count,
    string DocumentRevision, DateTimeOffset CreatedAt, bool Truncated, WordSearchOptions Search);
internal sealed record WordListPage(string ListId, int Offset, WordSearchHit[] Items, string? NextCursor);

/// <summary>Stores hits as JSON lines; only byte offsets are retained in memory.</summary>
internal sealed class WordResultListStore
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Cold = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Expiry = TimeSpan.FromHours(5);

    public WordListInfo Create(string owner, string directory, string documentId, string revision,
        string name, WordSearchHit[] hits, bool truncated, WordSearchOptions search)
    {
        Sweep();
        if (_entries.Values.Count(item => item.Owner == owner) > 32)
            throw new WordDomainException("RESULT_LIMIT_REACHED", "Close an older result list.");
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(directory, "word-list-" + id + ".jsonl");
        var offsets = new long[hits.Length];
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                for (var i = 0; i < hits.Length; i++)
                {
                    offsets[i] = stream.Position;
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(hits[i], Json);
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                }
            }
            StorePermissions.ProtectFile(path);
            var info = new WordListInfo(id, documentId, name, hits.Length, revision, DateTimeOffset.UtcNow, truncated, search);
            _entries[id] = new Entry(owner, path, info, offsets);
            return info;
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    public WordListInfo[] List(string owner)
    {
        Sweep();
        return _entries.Values.Where(item => item.Owner == owner)
            .Select(item => item.Info).OrderByDescending(item => item.CreatedAt).ToArray();
    }

    public WordListInfo Info(string owner, string listId) => Get(owner, listId).Info;
    public string DirectoryFor(string owner, string listId) => Path.GetDirectoryName(Get(owner, listId).Path)!;

    public WordListPage Page(string owner, string listId, int offset, int pageSize)
    {
        var entry = Get(owner, listId);
        if (offset < 0 || pageSize is < 1 or > 500) throw new WordDomainException("RANGE_INVALID", "Invalid page bounds.");
        var end = Math.Min(entry.Info.Count, offset + pageSize);
        var rows = new List<WordSearchHit>();
        if (offset < end)
        {
            var positions = entry.Offsets ??= BuildOffsets(entry.Path);
            using var stream = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            for (var index = offset; index < end; index++)
            {
                stream.Position = positions[index];
                using var buffer = new MemoryStream();
                int current;
                while ((current = stream.ReadByte()) >= 0 && current != '\n') buffer.WriteByte((byte)current);
                rows.Add(JsonSerializer.Deserialize<WordSearchHit>(buffer.ToArray(), Json)!);
            }
        }
        return new(listId, offset, rows.ToArray(), end < entry.Info.Count ? end.ToString() : null);
    }

    public WordSearchHit Item(string owner, string listId, int index)
    {
        var page = Page(owner, listId, index, 1);
        return page.Items.Length == 1 ? page.Items[0] :
            throw new WordDomainException("ANCHOR_NOT_FOUND", "The result index is outside the list.");
    }

    public bool Close(string owner, string listId)
    {
        if (!_entries.TryGetValue(listId, out var entry) || entry.Owner != owner) return false;
        if (!_entries.TryRemove(listId, out _)) return false;
        try { File.Delete(entry.Path); } catch (IOException) { }
        return true;
    }

    public void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            if (now - entry.LastAccess >= Expiry)
            {
                if (_entries.TryRemove(pair.Key, out _))
                    try { File.Delete(entry.Path); } catch (IOException) { }
            }
            else if (now - entry.LastAccess >= Cold) entry.Offsets = null;
        }
    }

    private Entry Get(string owner, string id)
    {
        Sweep();
        if (!_entries.TryGetValue(id, out var entry) || entry.Owner != owner)
            throw new WordDomainException("LIST_EXPIRED", "The result list is missing or expired.");
        entry.LastAccess = DateTimeOffset.UtcNow;
        return entry;
    }

    private static long[] BuildOffsets(string path)
    {
        var positions = new List<long>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        while (stream.Position < stream.Length)
        {
            positions.Add(stream.Position);
            int current;
            while ((current = stream.ReadByte()) >= 0 && current != '\n') { }
        }
        return positions.ToArray();
    }

    private sealed class Entry(string owner, string path, WordListInfo info, long[] offsets)
    {
        public string Owner { get; } = owner;
        public string Path { get; } = path;
        public WordListInfo Info { get; } = info;
        public long[]? Offsets { get; set; } = offsets;
        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;
    }
}
