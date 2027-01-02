namespace McpHost.Core.Diagnostics;

// One point per module and minute. Keep recent individual commands separately so a burst
// of polling doesn't evict the rest of the two hour timeline.
public sealed record CommandPoint(long Minute, string Module, string Tool, long Milliseconds, int Calls, int Errors, long Cpu = 0);
public sealed record CommandSnapshot(CommandPoint[] Points, CommandPoint[] Recent);
public sealed class CommandHistory
{
    private readonly Dictionary<(long,string),CommandPoint> buckets = [];
    private readonly Queue<CommandPoint> recent = new();
    public void Record(string module,string tool,long elapsed,bool failed,long cpu=0)
    {
        if (module is not ("demo" or "telegram_bot" or "telegram_user" or "video" or "bridge" or "element_user" or "word" or "excel" or "outlook")) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60;
        lock (buckets)
        {
            var item = new CommandPoint(now,module,tool,elapsed,1,failed ? 1 : 0,cpu);
            recent.Enqueue(item);
            if (recent.Count > 12) recent.Dequeue();
            var key = (now,module);
            buckets[key] = buckets.TryGetValue(key,out var old) ? item with {
                Cpu=old.Cpu+cpu, Calls = old.Calls+1, Milliseconds = old.Milliseconds+elapsed, Errors = old.Errors+item.Errors
            } : item;
            if (buckets.Count > 1080) Prune(now);
        }
    }
    private void Prune(long now)
    {
        foreach (var key in buckets.Keys.Where(x => x.Item1 <= now-120 || x.Item1 > now).ToArray()) buckets.Remove(key);
    }
    public CommandSnapshot Snapshot()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60;
        lock (buckets)
        {
            Prune(now);
            return new([..buckets.Values], [..recent.Reverse().Where(x => x.Minute > now-120)]);
        }
    }
}
