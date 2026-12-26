using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using McpHost.Contracts.Modules;

namespace McpHost.Core.Modules;

public sealed class DemoReadModule : IHostModule
{
    public const string ModuleId = "demo";
    public const string ToolName = "demo.list_items";
    public const int ItemCount = 237;
    private volatile ModuleState _state = ModuleState.Stopped;
    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Deterministic local synthetic read data.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        new(ToolName,
            """
            {"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":2147483647},"cursor":{"type":"string"}},"additionalProperties":false}
            """,
            """
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"}},"required":["id","title"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]},"complete":{"type":"boolean"}},"required":["items","next_cursor","complete"],"additionalProperties":false}
            """, ToolAccess.Read, "List synthetic demo items with an optional page limit and cursor.")
    ];
    public Task InitializeAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task StartAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); _state = ModuleState.Ready; return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken) { _state = ModuleState.Stopped; return Task.CompletedTask; }
    public ModuleStatus GetStatus() => new(_state);
    public ValueTask DisposeAsync() { _state = ModuleState.Stopped; return ValueTask.CompletedTask; }

    public bool ValidateArguments(string toolName, JsonElement arguments) => toolName == ToolName && TryRead(arguments, out _, out _);
    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (toolName != ToolName || !TryRead(arguments, out var requested, out var offset)) return ModuleResult.InvalidArguments();
        if (_state != ModuleState.Ready) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        var size = Math.Clamp(requested ?? context.Limits.PageSize, 1, context.Limits.MaxPageSize);
        var items = new List<Item>();
        for (var i = offset; i < Math.Min(offset + size, ItemCount); i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // Yield regularly so cancellation is observable during a page, without artificial sleep or I/O.
            await Task.Yield();
            context.CancellationToken.ThrowIfCancellationRequested();
            var ordinal = (i + 1).ToString("D4", CultureInfo.InvariantCulture);
            items.Add(new("demo-" + ordinal, "Synthetic item " + ordinal));
        }
        while (true)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var next = offset + items.Count;
            var payload = JsonSerializer.SerializeToElement(new
            {
                items = items.Select(i => new { id = i.Id, title = i.Title }),
                next_cursor = next < ItemCount ? EncodeCursor(next) : null,
                complete = next >= ItemCount
            });
            if (ExecutionResult.Success(context.CorrelationId, payload).ToJsonBytes().Length <= context.Limits.MaxResponseBytes)
                return ModuleResult.Success(payload);
            if (items.Count <= 1) return ModuleResult.Failure(ToolErrorCode.RESPONSE_TOO_LARGE);
            // A smaller page preserves all remaining items behind the next cursor.
            items.RemoveAt(items.Count - 1);
        }
    }

    private static bool TryRead(JsonElement args, out int? limit, out int offset)
    {
        limit = null; offset = 0;
        if (args.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "limit":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var requested) || requested < 1) return false;
                    limit = requested;
                    break;
                case "cursor":
                    if (property.Value.ValueKind != JsonValueKind.String || !DecodeCursor(property.Value.GetString(), out offset)) return false;
                    break;
                default: return false; // No identity, scope, correlation or deadline fields can be supplied here.
            }
        }
        return true;
    }
    private static string EncodeCursor(int offset)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(bytes, 0x50314331);
        BinaryPrimitives.WriteInt32BigEndian(bytes[4..], offset);
        return Convert.ToBase64String(bytes);
    }
    private static bool DecodeCursor(string? cursor, out int offset)
    {
        offset = 0;
        Span<byte> bytes = stackalloc byte[8];
        if (cursor is null || !Convert.TryFromBase64String(cursor, bytes, out var length) || length != 8 ||
            BinaryPrimitives.ReadInt32BigEndian(bytes) != 0x50314331) return false;
        offset = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
        return offset > 0 && offset < ItemCount && Convert.ToBase64String(bytes) == cursor;
    }
    private sealed record Item(string Id, string Title);
}
