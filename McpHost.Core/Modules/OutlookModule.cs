using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Outlook;

namespace McpHost.Core.Modules;

public sealed class OutlookModule : IHostModule
{
    public const string ModuleId = "outlook";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string OutputSchema = """{"type":"object","properties":{"resultType":{"type":"string"},"summary":{"type":"string"},"data":{},"warnings":{"type":"array"},"ambiguities":{"type":"array"},"truncated":{"type":"boolean"},"nextCursor":{"type":["string","null"]},"suggestedNextCalls":{"type":"array"}},"required":["resultType","summary","data","warnings","ambiguities","truncated","nextCursor","suggestedNextCalls"]}""";
    private static ToolDescriptor Read(string name, string schema, string description) => new(name, schema, OutputSchema, ToolAccess.Read, description);

    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Read classic Outlook mail using the current Windows profile and paged lists.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        Read("outlook_search_messages", """{"type":"object","properties":{"folderIds":{"type":"array","items":{"type":"string"}},"includeSubfolders":{"type":"boolean"},"text":{"type":"string"},"textFields":{"type":"array","items":{"type":"string"}},"textMode":{"type":"string"},"from":{"type":"string"},"to":{"type":"string"},"cc":{"type":"string"},"subject":{"type":"string"},"dateFrom":{"type":"string"},"dateTo":{"type":"string"},"unread":{"type":"boolean"},"hasAttachments":{"type":"boolean"},"categories":{"type":"array","items":{"type":"string"}},"importance":{"type":"integer"},"flagStatus":{"type":"integer"},"conversationId":{"type":"string"},"orderBy":{"type":"string"},"listName":{"type":"string"},"pageSize":{"type":"integer","minimum":1,"maximum":500},"maxItems":{"type":"integer","minimum":1},"allDates":{"type":"boolean"}},"additionalProperties":false}""", "Search Outlook mail into a disk-backed navigable message list."),
        Read("outlook_message_lists", """{"type":"object","properties":{"state":{"type":"string"},"includeStorageInfo":{"type":"boolean"}},"additionalProperties":false}""", "List your active Outlook message lists."),
        Read("outlook_message_list_page", """{"type":"object","properties":{"listId":{"type":"string"},"offset":{"type":"integer","minimum":0},"cursor":{"type":"string"},"pageSize":{"type":"integer","minimum":1,"maximum":500}},"required":["listId"],"additionalProperties":false}""", "Read one page of a message list."),
        Read("outlook_message_list_item", """{"type":"object","properties":{"listId":{"type":"string"},"index":{"type":"integer","minimum":0},"bodyMode":{"type":"string"},"maxChars":{"type":"integer","minimum":1}},"required":["listId","index"],"additionalProperties":false}""", "Read one message from a list, optionally with a plain-text body."),
        Read("outlook_message_list_refresh", """{"type":"object","properties":{"listId":{"type":"string"},"mode":{"type":"string","enum":["new","reconcile"]},"pageSize":{"type":"integer","minimum":1,"maximum":500}},"required":["listId","mode"],"additionalProperties":false}""", "Refresh a message list with new messages or reconcile all results."),
        Read("outlook_message_list_rename", """{"type":"object","properties":{"listId":{"type":"string"},"name":{"type":"string"}},"required":["listId","name"],"additionalProperties":false}""", "Rename a message list."),
        Read("outlook_message_list_close", """{"type":"object","properties":{"listId":{"type":"string"}},"required":["listId"],"additionalProperties":false}""", "Close a message list and remove its temporary files."),
        Read("outlook_profile_map", """{"type":"object","properties":{},"additionalProperties":false}""", "List Outlook stores in the running profile."),
        Read("outlook_list_folders", """{"type":"object","properties":{"storeId":{"type":"string"},"parentFolderId":{"type":"string"},"depth":{"type":"integer","minimum":1,"maximum":5},"pageSize":{"type":"integer","minimum":1,"maximum":500},"cursor":{"type":"string"}},"required":["storeId"],"additionalProperties":false}""", "Browse folder IDs in an Outlook store."),
        Read("outlook_get_message", """{"type":"object","properties":{"reference":{"type":"object"},"bodyMode":{"type":"string"},"maxChars":{"type":"integer","minimum":1}},"required":["reference"],"additionalProperties":false}""", "Read a message by store and entry identifiers."),
        Read("outlook_list_attachments", """{"type":"object","properties":{"reference":{"type":"object"}},"required":["reference"],"additionalProperties":false}""", "Read attachment metadata without loading attachment contents.")
    ];

    private OutlookStaDispatcher? _dispatcher;
    private OutlookMessageListStore? _lists;
    private OutlookComBackend? _backend;
    private volatile ModuleState _state = ModuleState.Stopped;

    public Task InitializeAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) { _state = ModuleState.Degraded; return Task.CompletedTask; }
        _lists = new OutlookMessageListStore(Path.Combine(Path.GetTempPath(), "McpHost.Outlook"));
        _dispatcher = new OutlookStaDispatcher();
        _backend = new OutlookComBackend(_dispatcher, _lists);
        _state = ModuleState.Ready;
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _state = ModuleState.Stopped;
        _dispatcher?.Dispose(); _dispatcher = null; _backend = null;
        _lists?.Dispose(); _lists = null;
        return Task.CompletedTask;
    }
    public ModuleStatus GetStatus() => new(_state);
    public async ValueTask DisposeAsync() { await StopAsync(CancellationToken.None); }

    public bool ValidateArguments(string toolName, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !Tools.Any(t => t.Name == toolName)) return false;
        try { return Validate(toolName, arguments); }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException) { return false; }
    }

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, arguments)) return ModuleResult.InvalidArguments();
        if (_state != ModuleState.Ready || _lists is null || _backend is null) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        try
        {
            var owner = context.ClientId;
            object data;
            string summary;
            string? nextCursor = null;
            var warnings = Array.Empty<string>();
            var truncated = false;
            switch (toolName)
            {
                case "outlook_search_messages":
                    var query = ParseQuery(arguments);
                    var info = await _backend.SearchAsync(owner, query, context.CancellationToken);
                    var first = _lists.Page(owner, info.ListId, 0, Math.Min(query.PageSize, context.Limits.MaxPageSize));
                    data = new { listId = info.ListId, list = info, page = first };
                    nextCursor = first.NextCursor;
                    summary = $"Found {info.Count} messages. The list can be paged by listId.";
                    if (info.Partial) { warnings = ["RESULT_LIMIT_REACHED: Narrow the search or increase maxItems within the system limit."]; truncated = true; }
                    break;
                case "outlook_message_lists":
                    data = new { lists = _lists.List(owner, Str(arguments, "state")) };
                    summary = "Active message lists.";
                    break;
                case "outlook_message_list_page":
                    var page = _lists.Page(owner, Required(arguments, "listId"), Int(arguments, "offset", 0),
                        Math.Min(Int(arguments, "pageSize", context.Limits.PageSize), context.Limits.MaxPageSize), Str(arguments, "cursor"));
                    data = page; nextCursor = page.NextCursor;
                    summary = $"Page at position {page.Offset}, {page.Items.Length} messages.";
                    break;
                case "outlook_message_list_item":
                    var item = _lists.Item(owner, Required(arguments, "listId"), Int(arguments, "index", 0));
                    var mode = Str(arguments, "bodyMode") ?? "none";
                    data = mode == "none" ? item : await _backend.GetMessageAsync(item.Reference, mode, Int(arguments, "maxChars", 4000), context.CancellationToken);
                    summary = "Message at the requested list position.";
                    break;
                case "outlook_message_list_refresh":
                    var refreshed = await _backend.RefreshAsync(owner, Required(arguments, "listId"),
                        Required(arguments, "mode"), Math.Min(Int(arguments, "pageSize", context.Limits.PageSize), context.Limits.MaxPageSize),
                        context.CancellationToken);
                    data = refreshed;
                    summary = $"List refreshed: {refreshed.AddedCount} added, {refreshed.UpdatedCount} updated, {refreshed.RemovedCount} removed.";
                    if (refreshed.List.Partial) { warnings = ["RESULT_LIMIT_REACHED: Narrow the search or increase maxItems within the system limit."]; truncated = true; }
                    break;
                case "outlook_message_list_rename":
                    data = _lists.Rename(owner, Required(arguments, "listId"), Required(arguments, "name"));
                    summary = "Message list renamed.";
                    break;
                case "outlook_message_list_close":
                    if (!_lists.Close(owner, Required(arguments, "listId"))) throw new OutlookListException(OutlookListError.NotFound);
                    data = new { closed = true }; summary = "Message list closed and temporary files removed.";
                    break;
                case "outlook_profile_map":
                    data = await _backend.ProfileMapAsync(context.CancellationToken);
                    summary = "Outlook profile stores.";
                    break;
                case "outlook_list_folders":
                    var offset = FolderOffset(Str(arguments, "cursor"));
                    data = await _backend.ListFoldersAsync(Required(arguments, "storeId"), Str(arguments, "parentFolderId"),
                        Int(arguments, "depth", 1), offset, Math.Min(Int(arguments, "pageSize", 50), context.Limits.MaxPageSize),
                        context.CancellationToken);
                    summary = "Outlook folders.";
                    break;
                case "outlook_get_message":
                    data = await _backend.GetMessageAsync(Reference(arguments), Str(arguments, "bodyMode") ?? "plain",
                        Int(arguments, "maxChars", 4000), context.CancellationToken);
                    summary = "Outlook message.";
                    break;
                case "outlook_list_attachments":
                    data = await _backend.ListAttachmentsAsync(Reference(arguments), context.CancellationToken);
                    summary = "Message attachment metadata.";
                    break;
                default: return ModuleResult.InvalidArguments();
            }
            return Envelope("success", summary, data, nextCursor, warnings, truncated);
        }
        catch (OutlookListException error) { return DomainError(error.Code switch
        {
            OutlookListError.NotFound => "LIST_NOT_FOUND",
            OutlookListError.Expired => "LIST_EXPIRED",
            OutlookListError.RevisionChanged => "LIST_REVISION_CHANGED",
            OutlookListError.StorageLimit => "LIST_STORAGE_LIMIT",
            OutlookListError.ResultLimit => "RESULT_LIMIT_REACHED", _ => "LIST_REVISION_CHANGED"
        }, error.Code == OutlookListError.ResultLimit
            ? "Narrow the search or increase maxItems within the system limit."
            : "Close old lists or restart navigation from the first page."); }
        catch (OutlookComException error) { return DomainError(error.Code, error.Message); }
        catch (COMException error) { return DomainError(error.HResult switch
        {
            unchecked((int)0x800401E3) => "OUTLOOK_NOT_RUNNING",
            unchecked((int)0x800401F3) or unchecked((int)0x80040154) => "OUTLOOK_NOT_RUNNING",
            unchecked((int)0x80010001) or unchecked((int)0x8001010A) => "COM_BUSY",
            unchecked((int)0x8004010F) => "OBJECT_NOT_FOUND",
            _ => "SEARCH_INDEX_UNAVAILABLE"
        }, "Check that classic Outlook is open, then retry or narrow the search."); }
        catch (OperationCanceledException) { return DomainError("OPERATION_CANCELLED", "Retry the request if still needed."); }
    }

    private static ModuleResult Envelope(string type, string summary, object data, string? nextCursor = null,
        string[]? warnings = null, bool truncated = false) =>
        ModuleResult.Success(JsonSerializer.SerializeToElement(new
        { resultType = type, summary, data, warnings = warnings ?? [], ambiguities = Array.Empty<string>(),
            truncated, nextCursor, suggestedNextCalls = Array.Empty<string>() }, Json));
    private static ModuleResult DomainError(string code, string action) => Envelope("error", code,
        new { code, explanation = code.Replace('_', ' '), suggestedAction = action });

    private static bool Validate(string tool, JsonElement args)
    {
        var allowed = tool switch
        {
            "outlook_search_messages" => "folderIds includeSubfolders text textFields textMode from to cc subject dateFrom dateTo unread hasAttachments categories importance flagStatus conversationId orderBy listName pageSize maxItems allDates",
            "outlook_message_lists" => "state includeStorageInfo",
            "outlook_message_list_page" => "listId offset cursor pageSize",
            "outlook_message_list_item" => "listId index bodyMode maxChars",
            "outlook_message_list_refresh" => "listId mode pageSize",
            "outlook_message_list_rename" => "listId name",
            "outlook_message_list_close" => "listId",
            "outlook_profile_map" => "",
            "outlook_list_folders" => "storeId parentFolderId depth pageSize cursor",
            "outlook_get_message" => "reference bodyMode maxChars",
            "outlook_list_attachments" => "reference",
            _ => throw new ArgumentException(nameof(tool))
        };
        var names = allowed.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (args.EnumerateObject().Any(p => !names.Contains(p.Name))) return false;
        switch (tool)
        {
            case "outlook_search_messages": ParseQuery(args); break;
            case "outlook_message_list_page":
                Required(args, "listId");
                if (Int(args, "offset", 0) < 0 || Int(args, "pageSize", 50) is < 1 or > 500) return false;
                break;
            case "outlook_message_list_item":
                Required(args, "listId");
                if (Int(args, "index", -1) < 0) return false;
                break;
            case "outlook_message_list_refresh":
                Required(args, "listId");
                if (Required(args, "mode") is not ("new" or "reconcile") || Int(args, "pageSize", 50) is < 1 or > 500) return false;
                break;
            case "outlook_message_list_rename": Required(args, "listId"); Required(args, "name"); break;
            case "outlook_message_list_close": Required(args, "listId"); break;
            case "outlook_get_message": Reference(args); break;
            case "outlook_list_attachments": Reference(args); break;
            case "outlook_list_folders":
                Required(args, "storeId"); FolderOffset(Str(args, "cursor"));
                if (Int(args, "depth", 1) is < 1 or > 5 || Int(args, "pageSize", 50) is < 1 or > 500) return false;
                break;
        }
        if (tool is "outlook_message_list_item" or "outlook_get_message")
        {
            var mode = Str(args, "bodyMode") ?? "plain";
            if (mode is not ("plain" or "none" or "html") || Int(args, "maxChars", 4000) is < 1 or > 100000) return false;
        }
        return true;
    }
    private static OutlookSearchQuery ParseQuery(JsonElement args)
    {
        var folders = Strings(args, "folderIds"); var fields = Strings(args, "textFields");
        var categories = Strings(args, "categories");
        var pageSize = Int(args, "pageSize", 50); var maxItems = Int(args, "maxItems", 100000);
        if (pageSize is < 1 or > 500 || maxItems < 1 || folders.Length > 64) throw new ArgumentException("Invalid search limits");
        return new(folders, Bool(args, "includeSubfolders") ?? false, Str(args, "text"), fields,
            Str(args, "textMode") ?? "phrase", Str(args, "from"), Str(args, "to"), Str(args, "cc"), Str(args, "subject"),
            Date(args, "dateFrom"), Date(args, "dateTo"), Bool(args, "unread"), Bool(args, "hasAttachments"),
            categories, NullableInt(args, "importance"), NullableInt(args, "flagStatus"), Str(args, "conversationId"),
            Str(args, "orderBy") ?? "receivedTime desc", Str(args, "listName"), pageSize, maxItems, Bool(args, "allDates") ?? false);
    }
    private static OutlookMessageRef Reference(JsonElement args)
    {
        if (!args.TryGetProperty("reference", out var element) || element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("reference required");
        var value = element.Deserialize<OutlookMessageRef>(Json) ?? throw new ArgumentException("Invalid reference");
        if (string.IsNullOrWhiteSpace(value.StoreId) || string.IsNullOrWhiteSpace(value.EntryId) ||
            string.IsNullOrWhiteSpace(value.FolderId) || string.IsNullOrWhiteSpace(value.MessageClass))
            throw new ArgumentException("Invalid reference");
        return value;
    }
    private static string Required(JsonElement args, string name) => Str(args, name) is { Length: > 0 } value ? value : throw new ArgumentException(name);
    private static string? Str(JsonElement args, string name) => !args.TryGetProperty(name, out var value) ? null :
        value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ArgumentException(name);
    private static string[] Strings(JsonElement args, string name) => !args.TryGetProperty(name, out var value) ? [] :
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
            ? value.EnumerateArray().Select(x => x.GetString()!).ToArray() : throw new ArgumentException(name);
    private static int Int(JsonElement args, string name, int fallback) => NullableInt(args, name) ?? fallback;
    private static int? NullableInt(JsonElement args, string name) => !args.TryGetProperty(name, out var value) ? null :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : throw new ArgumentException(name);
    private static bool? Bool(JsonElement args, string name) => !args.TryGetProperty(name, out var value) ? null :
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new ArgumentException(name);
    private static DateTimeOffset? Date(JsonElement args, string name) => Str(args, name) is { } value ?
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var date)
            ? date : throw new ArgumentException(name) : null;
    private static int FolderOffset(string? cursor)
    {
        if (cursor is null) return 0;
        try
        {
            return int.TryParse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor)), out var offset) && offset >= 0
                ? offset : throw new ArgumentException("cursor");
        }
        catch (FormatException) { throw new ArgumentException("cursor"); }
    }
}
