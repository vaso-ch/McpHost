using System.Text.Json;
using System.Text.Json.Serialization;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed record TelegramWatchInfo(Guid WatchId, string ClientId, string AgentId, TelegramPeer Peer,
    DateTimeOffset StartedAt, DateTimeOffset? ExpiresAt, string State, DateTimeOffset? LastDeliveredAt,
    int PendingCount, string? LastErrorCode, bool Grok = false, Guid? OwnerTaskId = null)
{
    [JsonIgnore] public string? KeyId { get; init; }
}

internal sealed record WatchRequest(Guid RequestId, int? Duration, DateTimeOffset StartedAt, DateTimeOffset? ExpiresAt,
    string State, bool IgnoreOutgoing = true, bool? IncludeText = null);
internal sealed record PendingMessage(Guid EventId, int MessageId, DateTimeOffset MessageDate,
    int Attempts = 0, DateTimeOffset? NextAttempt = null, List<WatchItem>? Batch = null, bool Sealed = false);

internal sealed class ChatWatch
{
    public required Guid WatchId { get; init; }
    public required long AccountId { get; init; }
    public required string ClientId { get; init; }
    public required string KeyId { get; set; }
    public required string AgentId { get; init; }
    public bool Grok { get; init; }
    public Guid? OwnerTaskId { get; set; }
    public required TelegramPeer Peer { get; init; }
    public required int Position { get; set; }
    public List<WatchRequest> Requests { get; init; } = [];
    public List<PendingMessage> Queue { get; init; } = [];
    public string State { get; set; } = "active";
    public string? ReadError { get; set; }
    public string? DeliveryError { get; set; }
    public string? BlockedRevision { get; set; }
    public DateTimeOffset? LastDeliveredAt { get; set; }
    [JsonIgnore] public bool Live => State is "active" or "paused";
    [JsonIgnore] public WatchRequest Current => Requests[^1];

    public TelegramWatchInfo Info() => new(WatchId, ClientId, AgentId, Peer, Current.StartedAt,
        Current.ExpiresAt, State, LastDeliveredAt, Queue.Count, DeliveryError ?? ReadError, Grok, OwnerTaskId) { KeyId = KeyId };

    public void Stop(string state)
    {
        State = state;
        ReadError = DeliveryError = BlockedRevision = null;
        OwnerTaskId = null;
        Queue.Clear();
    }
}

// The tray and the standalone host may run in separate processes. No lock spans network I/O.
// Each transaction replaces one complete snapshot, including positions, pending events and request receipts.
public sealed class TelegramWatchStore(string settingsDirectory)
{
    private readonly string _root = Path.Combine(Path.GetFullPath(settingsDirectory), "telegram-watches");
    private string PathName => Path.Combine(_root, "subscriptions.json");
    internal bool Exists => File.Exists(PathName);

    internal T Update<T>(Func<List<ChatWatch>, T> action)
    {
        StorePermissions.PrepareDirectory(_root);
        var lockPath = Path.Combine(_root, "subscriptions.lock");
        StorePermissions.RejectLink(lockPath);
        using var lease = Acquire(lockPath);
        StorePermissions.RejectLink(PathName);
        var before = Exists ? File.ReadAllBytes(PathName) : "[]"u8.ToArray();
        var data = JsonSerializer.Deserialize<List<ChatWatch>>(before) ?? throw new InvalidDataException();
        var result = action(data);
        var after = JsonSerializer.SerializeToUtf8Bytes(data);
        if (!before.AsSpan().SequenceEqual(after)) Replace(PathName, after);
        return result;
    }

    private static FileStream Acquire(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (attempt < 100 && (ex.HResult & 0xffff) is 32 or 33) { Thread.Sleep(10); }
        }
    }

    internal static void Replace(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            StorePermissions.ProtectFile(temporary);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public TelegramWatchInfo[] ListForTray() => !Exists ? [] : Update(rows =>
    {
        foreach (var row in rows.Where(w => w.Live && w.Current.ExpiresAt <= DateTimeOffset.UtcNow))
            row.Stop("expired");
        return rows.Where(w => w.Live).Select(w => w.Info()).ToArray();
    });

    public void SetOwnerTaskFromTray(Guid id, bool approved) => Update(rows =>
    {
        var watch = rows.SingleOrDefault(w => w.WatchId == id && w.Live && w.Grok);
        if (watch is null || watch.Current.ExpiresAt <= DateTimeOffset.UtcNow) return false;
        watch.OwnerTaskId = approved ? Guid.NewGuid() : null;
        return true;
    });

    public void StopFromTray(Guid id) => Update(rows =>
    {
        rows.FirstOrDefault(w => w.WatchId == id && w.Live)?.Stop("stopped");
        return true;
    });
}
