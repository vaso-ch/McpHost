using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Excel;

namespace McpHost.Core.Modules;

public sealed class ExcelModule : IHostModule
{
    public const string ModuleId = "excel";
    private const int MaxReadCells = 4096;
    private const int MaxEditCells = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string OutputSchema = """{"type":"object","properties":{"resultType":{"type":"string"},"summary":{"type":"string"},"data":{},"warnings":{"type":"array"},"ambiguities":{"type":"array"},"truncated":{"type":"boolean"},"nextCursor":{"type":["string","null"]},"workbookRevision":{"type":["string","null"]},"suggestedNextCalls":{"type":"array"}},"required":["resultType","summary","data","warnings","ambiguities","truncated","nextCursor","workbookRevision","suggestedNextCalls"]}""";
    private static ToolDescriptor Read(string name, string schema, string description) => new(name, schema, OutputSchema, ToolAccess.Read, description);
    private static ToolDescriptor Write(string name, string schema, string description) => new(name, schema, OutputSchema, ToolAccess.Write, description);

    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Inspect open classic Excel workbooks and apply bounded edit sessions.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        Read("excel_list_workbooks", """{"type":"object","properties":{"includeHidden":{"type":"boolean"}},"additionalProperties":false}""", "List open classic Excel workbooks."),
        Read("excel_workbook_map", """{"type":"object","properties":{"workbookId":{"type":"string"},"detailLevel":{"type":"string"},"refresh":{"type":"boolean"}},"required":["workbookId"],"additionalProperties":false}""", "List sheets and approximate used ranges in an open workbook."),
        Read("excel_get_range", """{"type":"object","properties":{"worksheetId":{"type":"string"},"rangeRef":{"type":"string"},"valueMode":{"type":"string"},"includeFormats":{"type":"boolean"},"maxCells":{"type":"integer","minimum":1,"maximum":4096}},"required":["worksheetId","rangeRef"],"additionalProperties":false}""", "Read a bounded A1 range as arrays of values, formulas, and optional number formats."),
        Write("excel_edit_begin", """{"type":"object","properties":{"workbookId":{"type":"string"},"expectedRevision":{"type":"string"},"backupPolicy":{"enum":["auto","always","none"]},"calculationPolicy":{"enum":["none","affected","worksheet","workbook"]}},"required":["workbookId","expectedRevision"],"additionalProperties":false}""", "Create an edit session without modifying the workbook."),
        Write("excel_edit_set_values", """{"type":"object","properties":{"editId":{"type":"string"},"worksheetId":{"type":"string"},"rangeRef":{"type":"string"},"values":{},"expectedRangeHash":{"type":"string"},"allowOverwriteFormulas":{"type":"boolean"}},"required":["editId","worksheetId","rangeRef","values"],"additionalProperties":false}""", "Stage a bounded batch of values."),
        Write("excel_edit_set_formulas", """{"type":"object","properties":{"editId":{"type":"string"},"worksheetId":{"type":"string"},"rangeRef":{"type":"string"},"formulas":{},"formulaNotation":{"enum":["R1C1"]},"expectedRangeHash":{"type":"string"}},"required":["editId","worksheetId","rangeRef","formulas"],"additionalProperties":false}""", "Stage a bounded batch of invariant R1C1 formulas."),
        Write("excel_edit_preview", """{"type":"object","properties":{"editId":{"type":"string"},"sampleLimit":{"type":"integer","minimum":1,"maximum":20},"includeDependencyImpact":{"type":"boolean"}},"required":["editId"],"additionalProperties":false}""", "Inspect staged changes and get a confirmation token."),
        Write("excel_edit_commit", """{"type":"object","properties":{"editId":{"type":"string"},"confirmationToken":{"type":"string"},"recalculate":{"enum":["none","affected","worksheet","workbook"]}},"required":["editId","confirmationToken"],"additionalProperties":false}""", "Revalidate and apply a previewed edit session."),
        Write("excel_edit_rollback", """{"type":"object","properties":{"editId":{"type":"string"}},"required":["editId"],"additionalProperties":false}""", "Discard an unapplied edit session.")
    ];

    private ExcelStaDispatcher? _dispatcher;
    private ExcelComBackend? _backend;
    private readonly ConcurrentDictionary<string, EditSession> _sessions = new(StringComparer.Ordinal);
    private volatile ModuleState _state = ModuleState.Stopped;

    public Task InitializeAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) { _state = ModuleState.Degraded; return Task.CompletedTask; }
        _dispatcher = new ExcelStaDispatcher();
        _backend = new ExcelComBackend(_dispatcher);
        _state = ModuleState.Ready;
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _state = ModuleState.Stopped;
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
                "excel_list_workbooks" => "includeHidden",
                "excel_workbook_map" => "workbookId detailLevel refresh",
                "excel_get_range" => "worksheetId rangeRef valueMode includeFormats maxCells",
                "excel_edit_begin" => "workbookId expectedRevision backupPolicy calculationPolicy",
                "excel_edit_set_values" => "editId worksheetId rangeRef values expectedRangeHash allowOverwriteFormulas",
                "excel_edit_set_formulas" => "editId worksheetId rangeRef formulas formulaNotation expectedRangeHash",
                "excel_edit_preview" => "editId sampleLimit includeDependencyImpact",
                "excel_edit_commit" => "editId confirmationToken recalculate",
                "excel_edit_rollback" => "editId",
                _ => ""
            };
            if (arguments.EnumerateObject().Any(item => !allowed.Split(' ').Contains(item.Name, StringComparer.Ordinal))) return false;
            if (toolName is "excel_get_range" or "excel_edit_set_values" or "excel_edit_set_formulas")
                Required(arguments, "rangeRef");
            if (toolName is "excel_workbook_map" or "excel_edit_begin") Required(arguments, "workbookId");
            if (toolName is "excel_edit_set_values" or "excel_edit_set_formulas" or "excel_get_range") Required(arguments, "worksheetId");
            if (toolName.StartsWith("excel_edit_", StringComparison.Ordinal) && toolName != "excel_edit_begin") Required(arguments, "editId");
            if (toolName == "excel_edit_begin") Required(arguments, "expectedRevision");
            if (toolName == "excel_edit_commit") Required(arguments, "confirmationToken");
            if (toolName == "excel_edit_set_values" && !arguments.TryGetProperty("values", out _)) return false;
            if (toolName == "excel_edit_set_formulas" && !arguments.TryGetProperty("formulas", out _)) return false;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or JsonException or OverflowException) { return false; }
    }

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, arguments)) return ModuleResult.InvalidArguments();
        if (_state != ModuleState.Ready || _backend is null) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        try
        {
            var token = context.CancellationToken;
            switch (toolName)
            {
                case "excel_list_workbooks":
                    var books = await _backend.ListWorkbooksAsync(Boolean(arguments, "includeHidden"), token);
                    return Envelope("success", $"{books.Length} open workbooks.", new { workbooks = books });
                case "excel_workbook_map":
                    var map = await _backend.WorkbookMapAsync(Required(arguments, "workbookId"), token);
                    return Envelope("success", $"{map.Sheets.Length} worksheets.", new { workbook = map.Book, worksheets = map.Sheets }, map.Book.WorkbookRevision,
                        ["UsedRange is an approximate extent; request specific ranges for data."]);
                case "excel_get_range":
                    var range = ParseRange(Required(arguments, "rangeRef"));
                    if (range.Cells > MaxReadCells) throw new ExcelDomainException("RANGE_TOO_LARGE", "The range exceeds 4096 cells.");
                    var maxCells = Number(arguments, "maxCells", MaxReadCells);
                    if (range.Cells > maxCells) throw new ExcelDomainException("RANGE_TOO_LARGE", "Narrow the range or increase maxCells within the limit.");
                    var read = await _backend.ReadRangeAsync(Required(arguments, "worksheetId"), range, Boolean(arguments, "includeFormats"), token);
                    return Envelope("success", $"Read {range.Cells} cells.", new { read.WorksheetId, read.RangeRef,
                        read.Data.Values, read.Data.FormulasR1C1, read.Data.NumberFormats, read.Data.RangeHash }, read.Book.WorkbookRevision);
                case "excel_edit_begin":
                    return await Begin(arguments, context);
                case "excel_edit_set_values":
                case "excel_edit_set_formulas":
                    return await Stage(toolName, arguments, context);
                case "excel_edit_preview":
                    return await Preview(arguments, context);
                case "excel_edit_commit":
                    return await Commit(arguments, context);
                case "excel_edit_rollback":
                    var session = Session(arguments, context.ClientId);
                    await session.Gate.WaitAsync(token);
                    try { EnsureOpen(session); session.Closed = true; _sessions.TryRemove(session.EditId, out _); return Envelope("success", "Unapplied edit session discarded.", new { session.EditId }); }
                    finally { session.Gate.Release(); }
                default: return ModuleResult.InvalidArguments();
            }
        }
        catch (ExcelDomainException error) { return Error(error.Code, error.Message); }
        catch (COMException error) when (error.HResult is unchecked((int)0x80010001) or unchecked((int)0x8001010A))
        { return Error("COM_BUSY", "Excel is busy. Retry after the current Excel operation completes."); }
        catch (COMException error) { return Error("COM_ERROR", $"Excel rejected the operation (0x{error.HResult:X8})."); }
        catch (OperationCanceledException) { return Error("OPERATION_CANCELLED", "The operation was cancelled."); }
    }

    private async Task<ModuleResult> Begin(JsonElement args, ModuleExecutionContext context)
    {
        var bookId = Required(args, "workbookId");
        var book = (await _backend!.ListWorkbooksAsync(true, context.CancellationToken)).FirstOrDefault(item => item.WorkbookId == bookId)
            ?? throw new ExcelDomainException("WORKBOOK_NOT_FOUND", "The workbook is no longer open.");
        if (book.WorkbookRevision != Required(args, "expectedRevision")) throw new ExcelDomainException("WORKBOOK_CHANGED", "Refresh the workbook map.");
        if (book.ReadOnly) throw new ExcelDomainException("WORKBOOK_READ_ONLY", "The workbook is read-only.");
        var session = new EditSession(Guid.NewGuid().ToString("N"), context.ClientId, bookId, book.WorkbookRevision,
            Optional(args, "backupPolicy") ?? "auto", Optional(args, "calculationPolicy") ?? "none");
        SweepSessions();
        if (_sessions.Values.Count(item => item.Owner == context.ClientId) >= 16)
            throw new ExcelDomainException("EDIT_LIMIT_EXCEEDED", "Close an older edit session before starting another.");
        _sessions[session.EditId] = session;
        return Envelope("success", "Edit session created; the workbook has not changed.", new { session.EditId, session.WorkbookId, session.ExpectedRevision }, book.WorkbookRevision);
    }

    private async Task<ModuleResult> Stage(string tool, JsonElement args, ModuleExecutionContext context)
    {
        var session = Session(args, context.ClientId);
        var address = ParseRange(Required(args, "rangeRef"));
        if (address.Cells > MaxEditCells) throw new ExcelDomainException("EDIT_LIMIT_EXCEEDED", "An edit operation exceeds 4096 cells.");
        var formulas = tool == "excel_edit_set_formulas";
        object?[][] matrix;
        try { matrix = ParseMatrix(args.GetProperty(formulas ? "formulas" : "values"), address, formulas); }
        catch (ArgumentException error)
        { throw new ExcelDomainException(error.Message is "RANGE_SIZE_MISMATCH" or "FORMULA_INVALID" ? error.Message : "RANGE_INVALID", error.Message); }
        await session.Gate.WaitAsync(context.CancellationToken);
        try
        {
            EnsureOpen(session);
            if (session.Operations.Sum(item => item.Range.Cells) + address.Cells > MaxEditCells)
                throw new ExcelDomainException("EDIT_LIMIT_EXCEEDED", "The edit session exceeds 4096 cells.");
            session.Operations.Add(new(Required(args, "worksheetId"), address, matrix, formulas,
                Optional(args, "expectedRangeHash"), Boolean(args, "allowOverwriteFormulas")));
            session.PreviewToken = null;
            session.Snapshots.Clear();
            return Envelope("success", $"Staged {address.Cells} cells without changing Excel.", new { session.EditId, operationCount = session.Operations.Count });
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
            if (session.Operations.Count == 0) throw new ExcelDomainException("EDIT_SESSION_EMPTY", "Stage an operation first.");
            session.Snapshots.Clear(); session.PreviewToken = null;
            var details = new List<object>();
            var sampleLimit = Math.Clamp(Number(args, "sampleLimit", 5), 1, 20);
            foreach (var operation in session.Operations)
            {
                var inspected = await _backend!.InspectEditRangeAsync(operation.WorksheetId, operation.Range, context.CancellationToken);
                Check(session, operation, inspected.Book, inspected.Data, inspected.Protected, inspected.Merged, inspected.ArrayFormula, inspected.Spill);
                session.Snapshots.Add(inspected.Data);
                details.Add(new { operation.WorksheetId, rangeRef = operation.Range.Address, cellCount = operation.Range.Cells,
                    mode = operation.Formulas ? "formulasR1C1" : "values", rangeHash = inspected.Data.RangeHash,
                    oldSample = Sample(inspected.Data.FormulasR1C1, sampleLimit), newSample = Sample(operation.NewData, sampleLimit) });
            }
            session.PreviewToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            return Envelope("success", "Preview ready. Confirm with the returned token.", new
            { session.EditId, operations = details, totalCells = session.Operations.Sum(item => item.Range.Cells),
                backupRequired = session.BackupPolicy == "always" || session.Operations.Sum(item => item.Range.Cells) > 1000,
                confirmationToken = session.PreviewToken }, session.ExpectedRevision);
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
            if (session.PreviewToken is null || session.PreviewToken != Required(args, "confirmationToken"))
                throw new ExcelDomainException("CONFIRMATION_REQUIRED", "Run preview and use its current confirmation token.");
            var writes = new List<ExcelComBackend.ExcelWrite>();
            for (var i = 0; i < session.Operations.Count; i++)
            {
                var operation = session.Operations[i];
                var inspected = await _backend!.InspectEditRangeAsync(operation.WorksheetId, operation.Range, context.CancellationToken);
                Check(session, operation, inspected.Book, inspected.Data, inspected.Protected, inspected.Merged, inspected.ArrayFormula, inspected.Spill);
                if (inspected.Data.RangeHash != session.Snapshots[i].RangeHash)
                    throw new ExcelDomainException("RANGE_CHANGED", "A target range changed after preview. Preview again.");
                writes.Add(new(operation.WorksheetId, operation.Range, operation.NewData, operation.Formulas, inspected.Data));
            }
            var needsBackup = session.BackupPolicy == "always" || writes.Sum(item => item.Range.Cells) > 1000;
            if (needsBackup && session.BackupPolicy == "none")
                throw new ExcelDomainException("STRUCTURAL_CHANGE_REQUIRES_BACKUP", "A change this large requires a backup.");
            string? backupPath = null;
            if (needsBackup)
            {
                if (context.Storage is null)
                    throw new ExcelDomainException("STRUCTURAL_CHANGE_REQUIRES_BACKUP", "Tool backup storage is unavailable.");
                backupPath = await _backend!.SaveBackupAsync(session.WorkbookId, context.Storage.PermanentDirectory, context.CancellationToken);
            }
            ExcelCommitResult result;
            try { result = await _backend!.ApplyAsync(session.WorkbookId, session.ExpectedRevision,
                Optional(args, "recalculate") ?? session.CalculationPolicy, writes, context.CancellationToken); }
            catch (ExcelDomainException error) when (error.Code == "PARTIAL_COMMIT" && backupPath is not null)
            { throw new ExcelDomainException("PARTIAL_COMMIT", error.Message + " Backup: " + backupPath); }
            session.Closed = true;
            _sessions.TryRemove(session.EditId, out _);
            return Envelope("success", "Changes applied and verified in Excel.",
                new { session.EditId, appliedOperations = writes.Count, totalCells = writes.Sum(item => item.Range.Cells), backupPath,
                    actual = result.ActualRanges.Select((range, index) => new { worksheetId = writes[index].WorksheetId,
                        rangeRef = writes[index].Range.Address, range.RangeHash,
                        valuesSample = Sample(range.Values, 20), formulasSample = Sample(range.FormulasR1C1, 20) }).ToArray() }, result.Book.WorkbookRevision);
        }
        finally { session.Gate.Release(); }
    }

    private static void Check(EditSession session, EditOperation operation, ExcelWorkbookInfo book, ExcelCellData data,
        bool protectedSheet, bool merged, bool arrayFormula, bool spill)
    {
        if (book.WorkbookId != session.WorkbookId || book.WorkbookRevision != session.ExpectedRevision)
            throw new ExcelDomainException("WORKBOOK_CHANGED", "The workbook changed; start a new edit session.");
        if (book.ReadOnly) throw new ExcelDomainException("WORKBOOK_READ_ONLY", "The workbook is read-only.");
        if (protectedSheet) throw new ExcelDomainException("SHEET_PROTECTED", "The worksheet is protected.");
        if (merged) throw new ExcelDomainException("MERGED_RANGE_CONFLICT", "Merged cells are not supported for this edit.");
        if (arrayFormula) throw new ExcelDomainException("ARRAY_FORMULA_CONFLICT", "Array formulas are not supported for this edit.");
        if (spill) throw new ExcelDomainException("SPILL_RANGE_CONFLICT", "Spill ranges are not supported for this edit.");
        if (operation.ExpectedRangeHash is not null && operation.ExpectedRangeHash != data.RangeHash)
            throw new ExcelDomainException("RANGE_CHANGED", "The expected range checksum does not match.");
        if (!operation.Formulas && !operation.AllowOverwriteFormulas && data.FormulasR1C1.SelectMany(row => row)
            .Any(value => value is string formula && formula.StartsWith('=') ))
            throw new ExcelDomainException("FORMULA_OVERWRITE_BLOCKED", "Set allowOverwriteFormulas=true to replace existing formulas.");
    }

    private EditSession Session(JsonElement args, string owner)
    {
        SweepSessions();
        var id = Required(args, "editId");
        return _sessions.TryGetValue(id, out var session) && session.Owner == owner && !session.Closed ? session :
            throw new ExcelDomainException("EDIT_SESSION_NOT_FOUND", "The edit session is not available to this client.");
    }

    private void SweepSessions()
    {
        var expiry = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var item in _sessions)
            if (item.Value.LastAccess < expiry && item.Value.Gate.Wait(0))
            {
                try { if (item.Value.LastAccess < expiry) { item.Value.Closed = true; _sessions.TryRemove(item.Key, out _); } }
                finally { item.Value.Gate.Release(); }
            }
    }

    private static void EnsureOpen(EditSession session)
    {
        if (session.Closed) throw new ExcelDomainException("EDIT_SESSION_NOT_FOUND", "The edit session has closed.");
        session.LastAccess = DateTimeOffset.UtcNow;
    }

    private static object?[][] ParseMatrix(JsonElement input, ExcelRangeRef range, bool formulas)
    {
        object?[][] matrix;
        if (input.ValueKind == JsonValueKind.Array)
        {
            matrix = input.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Array ?
                row.EnumerateArray().Select(value => ParseCell(value, formulas)).ToArray() :
                throw new ArgumentException("A matrix must contain rows.")).ToArray();
        }
        else
        {
            var value = ParseCell(input, formulas);
            matrix = Enumerable.Range(0, range.Rows).Select(_ => Enumerable.Repeat(value, range.Columns).ToArray()).ToArray();
        }
        if (matrix.Length != range.Rows || matrix.Any(row => row.Length != range.Columns))
            throw new ArgumentException("RANGE_SIZE_MISMATCH");
        return matrix;
    }

    private static object? ParseCell(JsonElement cell, bool formula)
    {
        if (formula)
        {
            if (cell.ValueKind != JsonValueKind.String || !cell.GetString()!.StartsWith('=') || cell.GetString()!.Length > 8192)
                throw new ArgumentException("FORMULA_INVALID");
            return cell.GetString();
        }
        return cell.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => cell.GetString(),
            JsonValueKind.Number => cell.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException("Unsupported cell value")
        };
    }

    private static object[] Sample(object?[][] values, int count) => values.SelectMany((row, rowIndex) =>
        row.Select((value, columnIndex) => new { row = rowIndex, column = columnIndex, value = value as object }))
        .Take(count).Cast<object>().ToArray();

    private static ExcelRangeRef ParseRange(string address) => ExcelRangeRef.TryParse(address, out var range) ? range :
        throw new ExcelDomainException("RANGE_INVALID", "Use a bounded A1 range such as A1:C10.");

    private static string Required(JsonElement args, string name) => args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! :
        throw new ArgumentException(name);
    private static string? Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Boolean(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    private static int Number(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
    private static ModuleResult Envelope(string type, string summary, object data, string? revision = null, string[]? warnings = null) =>
        ModuleResult.Success(JsonSerializer.SerializeToElement(new { resultType = type, summary, data,
            warnings = warnings ?? [], ambiguities = Array.Empty<string>(), truncated = false,
            nextCursor = (string?)null, workbookRevision = revision, suggestedNextCalls = Array.Empty<string>() }, Json));
    private static ModuleResult Error(string code, string explanation) => Envelope("error", code, new { code, explanation });

    private sealed record EditOperation(string WorksheetId, ExcelRangeRef Range, object?[][] NewData, bool Formulas,
        string? ExpectedRangeHash, bool AllowOverwriteFormulas);
    private sealed class EditSession(string editId, string owner, string workbookId, string expectedRevision, string backupPolicy, string calculationPolicy)
    {
        public string EditId { get; } = editId;
        public string Owner { get; } = owner;
        public string WorkbookId { get; } = workbookId;
        public string ExpectedRevision { get; } = expectedRevision;
        public string BackupPolicy { get; } = backupPolicy;
        public string CalculationPolicy { get; } = calculationPolicy;
        public List<EditOperation> Operations { get; } = [];
        public List<ExcelCellData> Snapshots { get; } = [];
        public string? PreviewToken { get; set; }
        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;
        public bool Closed { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}
