using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Word;

namespace McpHost.Core.Modules;

public sealed class WordModule : IHostModule
{
    public const string ModuleId = "word";
    private const string OutputSchema = """{"type":"object","properties":{"resultType":{"type":"string"},"summary":{"type":"string"},"data":{},"warnings":{"type":"array"},"ambiguities":{"type":"array"},"truncated":{"type":"boolean"},"nextCursor":{"type":["string","null"]},"documentRevision":{"type":["string","null"]},"suggestedNextCalls":{"type":"array"}},"required":["resultType","summary","data","warnings","ambiguities","truncated","nextCursor","documentRevision","suggestedNextCalls"]}""";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static ToolDescriptor Read(string name, string schema, string description) =>
        new(name, schema, OutputSchema, ToolAccess.Read, description);
    private static ToolDescriptor Write(string name, string schema, string description) =>
        new(name, schema, OutputSchema, ToolAccess.Write, description);
    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Read open classic Word documents through a dedicated COM STA.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        Read("word_list_documents", """{"type":"object","properties":{"includeHidden":{"type":"boolean"}},"additionalProperties":false}""", "List open classic Word documents."),
        Read("word_document_map", """{"type":"object","properties":{"documentId":{"type":"string"},"detailLevel":{"type":"string"},"storyTypes":{"type":"array","items":{"type":"integer"}},"refresh":{"type":"boolean"},"cursor":{"type":"string"}},"required":["documentId"],"additionalProperties":false}""", "Summarize sections, tables, comments, revisions and headings."),
        Read("word_get_outline", """{"type":"object","properties":{"documentId":{"type":"string"},"maxDepth":{"type":"integer","minimum":1,"maximum":9},"includeUnstyledHeadings":{"type":"boolean"},"cursor":{"type":"string"}},"required":["documentId"],"additionalProperties":false}""", "Read a bounded heading outline."),
        Read("word_get_block", """{"type":"object","properties":{"blockId":{"type":"string"},"maxChars":{"type":"integer","minimum":1,"maximum":10000},"includeObjects":{"type":"boolean"}},"required":["blockId"],"additionalProperties":false}""", "Read one heading block from the current structural map."),
        Read("word_get_range", """{"type":"object","properties":{"anchor":{"type":"object"},"maxChars":{"type":"integer","minimum":1,"maximum":10000},"includeFormatting":{"type":"boolean"}},"required":["anchor"],"additionalProperties":false}""", "Read an anchored main-story range after checking its text and context."),
        Read("word_list_tables", """{"type":"object","properties":{"documentId":{"type":"string"},"pageSize":{"type":"integer","minimum":1,"maximum":100},"cursor":{"type":"string"}},"required":["documentId"],"additionalProperties":false}""", "Page through document tables."),
        Read("word_get_table", """{"type":"object","properties":{"documentId":{"type":"string"},"tableId":{"type":"string"},"rowFrom":{"type":"integer","minimum":0},"rowCount":{"type":"integer","minimum":1,"maximum":100},"includeFormatting":{"type":"boolean"}},"required":["documentId","tableId"],"additionalProperties":false}""", "Read a bounded part of a table."),
        Read("word_list_comments", """{"type":"object","properties":{"documentId":{"type":"string"}},"required":["documentId"],"additionalProperties":false}""", "Read up to 500 document comments."),
        Read("word_list_revisions", """{"type":"object","properties":{"documentId":{"type":"string"},"author":{"type":"string"},"type":{"type":"string"}},"required":["documentId"],"additionalProperties":false}""", "Read up to 500 tracked changes."),
        Read("word_search", """{"type":"object","properties":{"documentId":{"type":"string"},"query":{"type":"string"},"matchCase":{"type":"boolean"},"wholeWord":{"type":"boolean"},"useWildcards":{"type":"boolean"},"pageSize":{"type":"integer","minimum":1,"maximum":500},"maxItems":{"type":"integer","minimum":1,"maximum":20000},"listName":{"type":"string"}},"required":["documentId","query"],"additionalProperties":false}""", "Search with Word Range.Find and create a disk-backed result list."),
        Read("word_result_lists", """{"type":"object","properties":{},"additionalProperties":false}""", "List active Word search results."),
        Read("word_result_list_page", """{"type":"object","properties":{"listId":{"type":"string"},"offset":{"type":"integer","minimum":0},"cursor":{"type":"string"},"pageSize":{"type":"integer","minimum":1,"maximum":500}},"required":["listId"],"additionalProperties":false}""", "Read one page of a Word result list."),
        Read("word_result_list_item", """{"type":"object","properties":{"listId":{"type":"string"},"index":{"type":"integer","minimum":0},"maxChars":{"type":"integer","minimum":1,"maximum":10000}},"required":["listId","index"],"additionalProperties":false}""", "Read one result by its checked anchor."),
        Read("word_result_list_refresh", """{"type":"object","properties":{"listId":{"type":"string"},"mode":{"enum":["validate","requery"]},"pageSize":{"type":"integer","minimum":1,"maximum":500}},"required":["listId"],"additionalProperties":false}""", "Revalidate or rerun a Word search result list."),
        Read("word_result_list_close", """{"type":"object","properties":{"listId":{"type":"string"}},"required":["listId"],"additionalProperties":false}""", "Close a Word result list and delete its temporary file."),
        Read("word_save_copy", """{"type":"object","properties":{"documentId":{"type":"string"},"targetFileName":{"type":"string"}},"required":["documentId","targetFileName"],"additionalProperties":false}""", "Save a separate copy in private tool storage without changing the source document."),
        Write("word_edit_begin", """{"type":"object","properties":{"documentId":{"type":"string"},"expectedRevision":{"type":"string"},"trackChangesMode":{"type":"string"}},"required":["documentId","expectedRevision"],"additionalProperties":false}""", "Create a plain-text edit session without modifying Word."),
        Write("word_edit_replace", """{"type":"object","properties":{"editId":{"type":"string"},"anchor":{"type":"object"},"text":{"type":"string"},"expectedTextHash":{"type":"string"}},"required":["editId","anchor","text"],"additionalProperties":false}""", "Stage a plain-text range replacement."),
        Write("word_edit_insert", """{"type":"object","properties":{"editId":{"type":"string"},"anchor":{"type":"object"},"position":{"enum":["before","after"]},"text":{"type":"string"}},"required":["editId","anchor","position","text"],"additionalProperties":false}""", "Stage text insertion before or after an anchor."),
        Write("word_edit_preview", """{"type":"object","properties":{"editId":{"type":"string"},"contextChars":{"type":"integer","minimum":0,"maximum":200}},"required":["editId"],"additionalProperties":false}""", "Inspect staged plain-text changes and get a confirmation token."),
        Write("word_edit_commit", """{"type":"object","properties":{"editId":{"type":"string"},"confirmationToken":{"type":"string"}},"required":["editId","confirmationToken"],"additionalProperties":false}""", "Revalidate, back up and apply a previewed edit session."),
        Write("word_edit_rollback", """{"type":"object","properties":{"editId":{"type":"string"}},"required":["editId"],"additionalProperties":false}""", "Discard an unapplied edit session.")
    ];

    private WordStaDispatcher? _dispatcher;
    private WordComBackend? _backend;
    private readonly WordResultListStore _lists = new();
    private readonly ConcurrentDictionary<string, WordBlock> _blocks = new(StringComparer.Ordinal);
    private DateTimeOffset _blocksLastAccess = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, EditSession> _sessions = new(StringComparer.Ordinal);
    private volatile ModuleState _state = ModuleState.Stopped;

    public Task InitializeAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) { _state = ModuleState.Degraded; return Task.CompletedTask; }
        _dispatcher = new WordStaDispatcher(); _backend = new WordComBackend(_dispatcher);
        _state = ModuleState.Ready;
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _state = ModuleState.Stopped;
        _blocks.Clear();
        _sessions.Clear();
        _dispatcher?.Dispose(); _dispatcher = null; _backend = null;
        return Task.CompletedTask;
    }
    public ModuleStatus GetStatus() => new(_state);
    public async ValueTask DisposeAsync() { await StopAsync(CancellationToken.None); }

    public bool ValidateArguments(string toolName, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !Tools.Any(tool => tool.Name == toolName)) return false;
        try
        {
            var allowed = toolName switch
            {
                "word_list_documents" => "includeHidden",
                "word_document_map" => "documentId detailLevel storyTypes refresh cursor",
                "word_get_outline" => "documentId maxDepth includeUnstyledHeadings cursor",
                "word_get_block" => "blockId maxChars includeObjects",
                "word_get_range" => "anchor maxChars includeFormatting",
                "word_list_tables" => "documentId pageSize cursor",
                "word_get_table" => "documentId tableId rowFrom rowCount includeFormatting",
                "word_list_comments" => "documentId",
                "word_list_revisions" => "documentId author type",
                "word_search" => "documentId query matchCase wholeWord useWildcards pageSize maxItems listName",
                "word_result_lists" => "",
                "word_result_list_page" => "listId offset cursor pageSize",
                "word_result_list_item" => "listId index maxChars",
                "word_result_list_refresh" => "listId mode pageSize",
                "word_result_list_close" => "listId",
                "word_save_copy" => "documentId targetFileName",
                "word_edit_begin" => "documentId expectedRevision trackChangesMode",
                "word_edit_replace" => "editId anchor text expectedTextHash",
                "word_edit_insert" => "editId anchor position text",
                "word_edit_preview" => "editId contextChars",
                "word_edit_commit" => "editId confirmationToken",
                "word_edit_rollback" => "editId",
                _ => ""
            };
            var names = allowed.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            if (arguments.EnumerateObject().Any(item => !names.Contains(item.Name))) return false;
            if (toolName is "word_document_map" or "word_get_outline" or "word_list_tables" or
                "word_get_table" or "word_list_comments" or "word_list_revisions" or "word_search" or "word_save_copy" or "word_edit_begin")
                Required(arguments, "documentId");
            if (toolName == "word_get_block") Required(arguments, "blockId");
            if (toolName == "word_get_table") Required(arguments, "tableId");
            if (toolName == "word_search") Required(arguments, "query");
            if (toolName is "word_result_list_page" or "word_result_list_item" or "word_result_list_refresh" or "word_result_list_close") Required(arguments, "listId");
            if (toolName == "word_result_list_item" && Number(arguments, "index", -1) < 0) return false;
            if (toolName == "word_save_copy") Required(arguments, "targetFileName");
            if (toolName == "word_get_range") ParseAnchor(arguments.GetProperty("anchor"));
            if (toolName is "word_edit_replace" or "word_edit_insert")
            {
                Required(arguments, "editId"); ParseAnchor(arguments.GetProperty("anchor"));
                if (!arguments.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) return false;
            }
            if (toolName is "word_edit_preview" or "word_edit_commit" or "word_edit_rollback") Required(arguments, "editId");
            if (toolName == "word_edit_begin") Required(arguments, "expectedRevision");
            if (toolName == "word_edit_commit") Required(arguments, "confirmationToken");
            if (toolName == "word_edit_insert" && Optional(arguments, "position") is not ("before" or "after")) return false;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or JsonException) { return false; }
    }

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement args, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, args)) return ModuleResult.InvalidArguments();
        if (_state != ModuleState.Ready || _backend is null) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        try
        {
            var token = context.CancellationToken;
            switch (toolName)
            {
                case "word_list_documents":
                    var documents = await _backend.ListDocumentsAsync(Boolean(args, "includeHidden"), token);
                    return Envelope("success", $"{documents.Length} open documents.", new { documents });
                case "word_document_map":
                case "word_get_outline":
                    var outline = await _backend.OutlineAsync(Required(args, "documentId"),
                        Math.Clamp(Number(args, "maxDepth", 9), 1, 9), Cursor(args), token);
                    if (DateTimeOffset.UtcNow - _blocksLastAccess > TimeSpan.FromMinutes(10) || _blocks.Count > 10000)
                        _blocks.Clear();
                    foreach (var heading in outline.Outline) _blocks[heading.BlockId] = heading;
                    _blocksLastAccess = DateTimeOffset.UtcNow;
                    var data = toolName == "word_document_map" ? (object)new { document = outline.Document,
                        headingOutline = outline.Outline, outlineTruncated = outline.NextOffset is not null } :
                        new { document = outline.Document, headings = outline.Outline, outlineTruncated = outline.NextOffset is not null };
                    return Envelope("success", $"{outline.Outline.Length} headings in the scanned part of the document.", data,
                        outline.Document.DocumentRevision, outline.NextOffset is not null,
                        new[] { outline.NextOffset is not null ? "Use nextCursor to continue the outline scan." : null,
                            toolName == "word_document_map" ? "Only the main story and heading outline are indexed." : null,
                            Boolean(args, "includeUnstyledHeadings") ? "Unstyled headings are not detected." : null }
                            .Where(message => message is not null).Select(message => message!).ToArray(),
                        nextCursor: outline.NextOffset?.ToString());
                case "word_get_block":
                    if (DateTimeOffset.UtcNow - _blocksLastAccess > TimeSpan.FromMinutes(10)) _blocks.Clear();
                    if (!_blocks.TryGetValue(Required(args, "blockId"), out var block))
                        throw new WordDomainException("ANCHOR_NOT_FOUND", "Get the document map again to locate this block.");
                    _blocksLastAccess = DateTimeOffset.UtcNow;
                    var blockData = await _backend.ReadRangeAsync(block.Anchor, Math.Clamp(Number(args, "maxChars", 4000), 1, 10000), token);
                    return Envelope("success", "Heading block.", new { block, range = blockData }, truncated: blockData.Truncated,
                        warnings: Boolean(args, "includeObjects") ? ["Embedded objects are not included."] : []);
                case "word_get_range":
                    var anchor = ParseAnchor(args.GetProperty("anchor"));
                    var range = await _backend.ReadRangeAsync(anchor, Math.Clamp(Number(args, "maxChars", 4000), 1, 10000), token);
                    return Envelope("success", $"Read {range.Text.Length} characters.", range, truncated: range.Truncated,
                        warnings: Boolean(args, "includeFormatting") ? ["Formatting is not included."] : []);
                case "word_list_tables":
                    var offset = Cursor(args);
                    var tables = await _backend.ListTablesAsync(Required(args, "documentId"), offset,
                        Math.Clamp(Number(args, "pageSize", 25), 1, 100), token);
                    return Envelope("success", $"{tables.Tables.Length} tables in this page.", new { tables.Tables },
                        tables.Document.DocumentRevision, nextCursor: tables.NextOffset?.ToString());
                case "word_get_table":
                    var table = await _backend.GetTableAsync(Required(args, "documentId"), Required(args, "tableId"),
                        Math.Max(0, Number(args, "rowFrom", 0)), Math.Clamp(Number(args, "rowCount", 20), 1, 100), token);
                    return Envelope("success", "Table rows.", new { table.Table, table.Rows }, table.Document.DocumentRevision, table.Truncated,
                        warnings: Boolean(args, "includeFormatting") ? ["Formatting is not included."] : []);
                case "word_list_comments":
                    var comments = await _backend.CommentsAsync(Required(args, "documentId"), token);
                    return Envelope("success", $"{comments.Comments.Length} comments.", new { comments.Comments }, comments.Document.DocumentRevision, comments.Truncated);
                case "word_list_revisions":
                    var revisions = await _backend.RevisionsAsync(Required(args, "documentId"), token);
                    var filtered = revisions.Revisions.Where(item =>
                        (Optional(args, "author") is not { } author || item.Author.Equals(author, StringComparison.OrdinalIgnoreCase)) &&
                        (Optional(args, "type") is not { } type || item.Type.Equals(type, StringComparison.OrdinalIgnoreCase))).ToArray();
                    return Envelope("success", $"{filtered.Length} revisions.", new { revisions = filtered }, revisions.Document.DocumentRevision, revisions.Truncated);
                case "word_search":
                    var query = Required(args, "query");
                    if (query.Length > 255) throw new WordDomainException("RANGE_TOO_LARGE", "Shorten the search query.");
                    var search = await _backend.SearchAsync(Required(args, "documentId"), query, Boolean(args, "matchCase"),
                        Boolean(args, "wholeWord"), Boolean(args, "useWildcards"),
                        Math.Clamp(Number(args, "maxItems", 1000), 1, 20000), token);
                    if (context.Storage is null) throw new WordDomainException("RESULT_LIMIT_REACHED", "Temporary list storage is unavailable.");
                    var options = new WordSearchOptions(query, Boolean(args, "matchCase"), Boolean(args, "wholeWord"),
                        Boolean(args, "useWildcards"), Math.Clamp(Number(args, "maxItems", 1000), 1, 20000));
                    var info = _lists.Create(context.ClientId, context.Storage.TemporaryDirectory, search.Document.DocumentId,
                        search.Document.DocumentRevision, Optional(args, "listName") ?? query, search.Hits, search.Truncated, options);
                    var first = _lists.Page(context.ClientId, info.ListId, 0, Math.Clamp(Number(args, "pageSize", 50), 1, 500));
                    return Envelope("success", $"Found {info.Count} matches.", new { list = info, page = first },
                        search.Document.DocumentRevision, search.Truncated, nextCursor: first.NextCursor);
                case "word_result_lists":
                    return Envelope("success", "Active Word result lists.", new { lists = _lists.List(context.ClientId) });
                case "word_result_list_page":
                    var listInfo = _lists.Info(context.ClientId, Required(args, "listId"));
                    await CheckListRevision(listInfo, token);
                    var page = _lists.Page(context.ClientId, listInfo.ListId, Cursor(args),
                        Math.Clamp(Number(args, "pageSize", 50), 1, 500));
                    return Envelope("success", $"{page.Items.Length} results.", page, listInfo.DocumentRevision, nextCursor: page.NextCursor);
                case "word_result_list_item":
                    var itemInfo = _lists.Info(context.ClientId, Required(args, "listId"));
                    await CheckListRevision(itemInfo, token);
                    var hit = _lists.Item(context.ClientId, itemInfo.ListId, Number(args, "index", 0));
                    var body = await _backend.ReadRangeAsync(hit.Anchor, Math.Clamp(Number(args, "maxChars", 2000), 1, 10000), token);
                    return Envelope("success", "Search result.", new { hit, range = body }, itemInfo.DocumentRevision, body.Truncated);
                case "word_result_list_refresh":
                    var prior = _lists.Info(context.ClientId, Required(args, "listId"));
                    if (Optional(args, "mode") == "validate")
                    {
                        await CheckListRevision(prior, token);
                        return Envelope("success", "Result list still matches the document revision.", prior, prior.DocumentRevision);
                    }
                    var refreshed = await _backend.SearchAsync(prior.DocumentId, prior.Search.Query,
                        prior.Search.MatchCase, prior.Search.WholeWord, prior.Search.Wildcards, prior.Search.MaxItems, token);
                    var replacement = _lists.Create(context.ClientId, _lists.DirectoryFor(context.ClientId, prior.ListId),
                        prior.DocumentId, refreshed.Document.DocumentRevision, prior.Name, refreshed.Hits,
                        refreshed.Truncated, prior.Search);
                    var refreshedPage = _lists.Page(context.ClientId, replacement.ListId, 0,
                        Math.Clamp(Number(args, "pageSize", 50), 1, 500));
                    _lists.Close(context.ClientId, prior.ListId);
                    return Envelope("success", "Result list refreshed.", new { list = replacement, page = refreshedPage },
                        replacement.DocumentRevision, replacement.Truncated, nextCursor: refreshedPage.NextCursor);
                case "word_result_list_close":
                    if (!_lists.Close(context.ClientId, Required(args, "listId")))
                        throw new WordDomainException("LIST_EXPIRED", "The result list is missing or expired.");
                    return Envelope("success", "Result list closed.", new { closed = true });
                case "word_save_copy":
                    if (context.Storage is null) throw new WordDomainException("RESULT_LIMIT_REACHED", "Copy storage is unavailable.");
                    var path = await _backend.SaveCopyAsync(Required(args, "documentId"), context.Storage.PermanentDirectory,
                        Required(args, "targetFileName"), token);
                    return Envelope("success", "A separate document copy was saved.", new { path });
                case "word_edit_begin": return await Begin(args, context);
                case "word_edit_replace":
                case "word_edit_insert": return await Stage(toolName, args, context);
                case "word_edit_preview": return await Preview(args, context);
                case "word_edit_commit": return await Commit(args, context);
                case "word_edit_rollback":
                    var session = Session(args, context.ClientId);
                    await session.Gate.WaitAsync(token);
                    try
                    {
                        EnsureOpen(session);
                        session.Closed = true; _sessions.TryRemove(session.EditId, out _);
                        return Envelope("success", "Unapplied edit session discarded.", new { session.EditId });
                    }
                    finally { session.Gate.Release(); }
                default: return ModuleResult.InvalidArguments();
            }
        }
        catch (WordDomainException error) { return Error(error.Code, error.Message); }
        catch (COMException error) when (error.HResult is unchecked((int)0x80010001) or unchecked((int)0x8001010A))
        { return Error("COM_BUSY", "Word is busy. Retry after the current operation completes."); }
        catch (COMException error) { return Error("COM_ERROR", $"Word rejected the operation (0x{error.HResult:X8})."); }
        catch (OperationCanceledException) { return Error("OPERATION_CANCELLED", "The operation was cancelled."); }
    }

    private async Task CheckListRevision(WordListInfo info, CancellationToken token)
    {
        var current = await _backend!.DescribeAsync(info.DocumentId, token);
        if (current.DocumentRevision != info.DocumentRevision)
            throw new WordDomainException("DOCUMENT_CHANGED", "The document changed after this list was created.");
    }

    private async Task<ModuleResult> Begin(JsonElement args, ModuleExecutionContext context)
    {
        if (Optional(args, "trackChangesMode") is { } mode && mode != "preserve")
            throw new WordDomainException("DOCUMENT_PROTECTED", "Only trackChangesMode=preserve is supported.");
        var document = await _backend!.DescribeAsync(Required(args, "documentId"), context.CancellationToken);
        if (document.DocumentRevision != Required(args, "expectedRevision"))
            throw new WordDomainException("DOCUMENT_CHANGED", "Refresh the document map.");
        if (document.ReadOnly) throw new WordDomainException("DOCUMENT_PROTECTED", "The document is read-only.");
        SweepSessions();
        if (_sessions.Values.Count(item => item.Owner == context.ClientId) >= 16)
            throw new WordDomainException("RESULT_LIMIT_REACHED", "Close an older edit session.");
        var session = new EditSession(Guid.NewGuid().ToString("N"), context.ClientId, document.DocumentId, document.DocumentRevision);
        _sessions[session.EditId] = session;
        return Envelope("success", "Edit session created; the document has not changed.",
            new { session.EditId, session.DocumentId, session.ExpectedRevision }, document.DocumentRevision);
    }

    private async Task<ModuleResult> Stage(string tool, JsonElement args, ModuleExecutionContext context)
    {
        var session = Session(args, context.ClientId);
        var anchor = ParseAnchor(args.GetProperty("anchor"));
        var text = args.GetProperty("text").GetString()!;
        if (anchor.DocumentId != session.DocumentId || text.Length > 10000 ||
            text.Any(character => char.IsControl(character) && character != '\t'))
            throw new WordDomainException("RANGE_TOO_LARGE", "Stage up to 10000 plain-text characters within one paragraph.");
        if (tool == "word_edit_insert")
            anchor = await _backend!.InsertionAnchorAsync(anchor, Required(args, "position"), context.CancellationToken);
        else if (Optional(args, "expectedTextHash") is { } hash && hash != anchor.TextHash)
            throw new WordDomainException("ANCHOR_AMBIGUOUS", "The expected text hash does not match the anchor.");
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            EnsureOpen(session);
            if (session.Operations.Count >= 20 || session.Operations.Sum(item => item.Text.Length) + text.Length > 20000)
                throw new WordDomainException("RANGE_TOO_LARGE", "This edit session exceeds its text limit.");
            if (session.Operations.Any(item => anchor.RangeStart <= item.Anchor.RangeEnd && item.Anchor.RangeStart <= anchor.RangeEnd))
                throw new WordDomainException("ANCHOR_AMBIGUOUS", "Staged ranges must not overlap or touch.");
            session.Operations.Add(new(anchor, text));
            session.ConfirmationToken = null; session.Snapshots.Clear();
            return Envelope("success", "Text staged without changing Word.", new { session.EditId, operationCount = session.Operations.Count });
        }
        finally { session.Gate.Release(); }
    }

    private async Task<ModuleResult> Preview(JsonElement args, ModuleExecutionContext context)
    {
        var session = Session(args, context.ClientId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            EnsureOpen(session);
            if (session.Operations.Count == 0) throw new WordDomainException("EDIT_SESSION_NOT_FOUND", "Stage a text edit first.");
            session.ConfirmationToken = null; session.Snapshots.Clear();
            var details = new List<object>();
            var contextChars = Math.Clamp(Number(args, "contextChars", 40), 0, 200);
            foreach (var operation in session.Operations)
            {
                var inspection = await _backend!.InspectEditAsync(operation.Anchor, context.CancellationToken);
                if (inspection.Document.DocumentRevision != session.ExpectedRevision)
                    throw new WordDomainException("DOCUMENT_CHANGED", "The document changed after the session began.");
                session.Snapshots.Add(inspection.OldText);
                details.Add(new { anchor = inspection.Anchor, oldText = inspection.OldText, newText = operation.Text,
                    before = new string(inspection.Anchor.ContextBefore.TakeLast(contextChars).ToArray()),
                    after = new string(inspection.Anchor.ContextAfter.Take(contextChars).ToArray()) });
            }
            session.ConfirmationToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            return Envelope("success", "Preview ready; commit requires the returned token and a document backup.",
                new { session.EditId, operations = details, backupRequired = true, confirmationToken = session.ConfirmationToken }, session.ExpectedRevision);
        }
        finally { session.Gate.Release(); }
    }

    private async Task<ModuleResult> Commit(JsonElement args, ModuleExecutionContext context)
    {
        var session = Session(args, context.ClientId);
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            EnsureOpen(session);
            if (session.ConfirmationToken is null || session.ConfirmationToken != Required(args, "confirmationToken"))
                throw new WordDomainException("CONFIRMATION_REQUIRED", "Preview again and provide its current token.");
            var writes = new List<WordWrite>();
            for (var i = 0; i < session.Operations.Count; i++)
            {
                var operation = session.Operations[i];
                var inspection = await _backend!.InspectEditAsync(operation.Anchor, context.CancellationToken);
                if (inspection.Document.DocumentRevision != session.ExpectedRevision || inspection.OldText != session.Snapshots[i])
                    throw new WordDomainException("DOCUMENT_CHANGED", "The document or target text changed after preview.");
                writes.Add(new(operation.Anchor, operation.Text, inspection.OldText));
            }
            if (context.Storage is null)
                throw new WordDomainException("CONFIRMATION_REQUIRED", "Private backup storage is unavailable.");
            var info = await _backend!.DescribeAsync(session.DocumentId, context.CancellationToken);
            if (info.FullName is null)
                throw new WordDomainException("CONFIRMATION_REQUIRED", "Save the document before committing an edit.");
            var backupFile = "word-backup-" + Guid.NewGuid().ToString("N") + Path.GetExtension(info.FullName);
            var backupPath = await _backend.SaveCopyAsync(session.DocumentId, context.Storage.PermanentDirectory,
                backupFile, context.CancellationToken);
            WordCommitResult result;
            try { result = await _backend.ApplyEditsAsync(session.DocumentId, session.ExpectedRevision, writes, context.CancellationToken); }
            catch (WordDomainException error) when (error.Code == "PARTIAL_COMMIT")
            { throw new WordDomainException("PARTIAL_COMMIT", error.Message + " Backup: " + backupPath); }
            session.Closed = true; _sessions.TryRemove(session.EditId, out _); _blocks.Clear();
            return Envelope("success", "Plain-text changes applied and verified.",
                new { session.EditId, backupPath, actual = result.Results }, result.Document.DocumentRevision);
        }
        finally { session.Gate.Release(); }
    }

    private EditSession Session(JsonElement args, string owner)
    {
        SweepSessions();
        var id = Required(args, "editId");
        return _sessions.TryGetValue(id, out var session) && session.Owner == owner && !session.Closed ? session :
            throw new WordDomainException("EDIT_SESSION_NOT_FOUND", "The edit session is missing or belongs to another client.");
    }
    private void SweepSessions()
    {
        var expiry = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var pair in _sessions)
            if (pair.Value.LastAccess < expiry && pair.Value.Gate.Wait(0))
            {
                try { if (pair.Value.LastAccess < expiry) { pair.Value.Closed = true; _sessions.TryRemove(pair.Key, out _); } }
                finally { pair.Value.Gate.Release(); }
            }
    }
    private static void EnsureOpen(EditSession session)
    {
        if (session.Closed) throw new WordDomainException("EDIT_SESSION_NOT_FOUND", "The edit session is closed.");
        session.LastAccess = DateTimeOffset.UtcNow;
    }

    private static WordAnchor ParseAnchor(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("anchor");
        var documentId = Required(input, "documentId");
        var story = Number(input, "storyType", 1);
        var start = Number(input, "rangeStart", -1);
        var end = Number(input, "rangeEnd", -1);
        var hash = Required(input, "textHash");
        var before = Optional(input, "contextBefore") ?? "";
        var after = Optional(input, "contextAfter") ?? "";
        if (start < 0 || end < start) throw new ArgumentException("anchor");
        var path = input.TryGetProperty("headingPath", out var headings) && headings.ValueKind == JsonValueKind.Array ?
            headings.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        return new(documentId, story, start, end, hash, before, after, path);
    }
    private static int Cursor(JsonElement args)
    {
        if (Optional(args, "cursor") is { } cursor)
            return int.TryParse(cursor, out var offset) && offset >= 0 ? offset : throw new WordDomainException("RANGE_INVALID", "Invalid cursor.");
        return Math.Max(0, Number(args, "offset", 0));
    }
    private static string Required(JsonElement args, string name) => args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! :
        throw new ArgumentException(name);
    private static string? Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int Number(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
    private static bool Boolean(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    private static ModuleResult Envelope(string type, string summary, object data, string? revision = null,
        bool truncated = false, string[]? warnings = null, string? nextCursor = null) =>
        ModuleResult.Success(JsonSerializer.SerializeToElement(new { resultType = type, summary, data,
            warnings = warnings ?? [], ambiguities = Array.Empty<string>(), truncated, nextCursor,
            documentRevision = revision, suggestedNextCalls = Array.Empty<string>() }, Json));
    private static ModuleResult Error(string code, string explanation) => Envelope("error", code, new { code, explanation });

    private sealed record EditOperation(WordAnchor Anchor, string Text);
    private sealed class EditSession(string editId, string owner, string documentId, string expectedRevision)
    {
        public string EditId { get; } = editId;
        public string Owner { get; } = owner;
        public string DocumentId { get; } = documentId;
        public string ExpectedRevision { get; } = expectedRevision;
        public List<EditOperation> Operations { get; } = [];
        public List<string> Snapshots { get; } = [];
        public string? ConfirmationToken { get; set; }
        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;
        public bool Closed { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}
