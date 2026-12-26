using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Excel;

internal sealed class ExcelDomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed record ExcelWorkbookInfo(string WorkbookId, string Name, string? FullName, bool Saved,
    bool ReadOnly, bool Visible, string WorkbookRevision, int WorksheetCount);
internal sealed record ExcelSheetInfo(string WorksheetId, string Name, int Index, string UsedRange,
    bool Visible, bool Protected);
internal sealed record ExcelCellData(object?[][] Values, object?[][] FormulasR1C1, object?[][]? NumberFormats,
    string RangeHash);
internal sealed record ExcelCommitResult(ExcelWorkbookInfo Book, ExcelCellData[] ActualRanges);

/// <summary>All methods that touch Excel execute on one STA. DTOs never contain COM references.</summary>
internal sealed class ExcelComBackend(ExcelStaDispatcher dispatcher)
{
    private readonly string _session = Guid.NewGuid().ToString("N");
    private const int XlFormulas = -4123;

    public Task<ExcelWorkbookInfo[]> ListWorkbooksAsync(bool includeHidden, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithApplication(app =>
        {
            dynamic books = app.Workbooks;
            try
            {
                var count = (int)books.Count;
                var result = new List<ExcelWorkbookInfo>(count);
                for (var i = 1; i <= count; i++)
                {
                    dynamic book = books.Item(i);
                    try
                    {
                        var info = DescribeBook((object)book);
                        if (includeHidden || info.Visible) result.Add(info);
                    }
                    finally { Release(book); }
                }
                return result.ToArray();
            }
            finally { Release(books); }
        }), token);

    public Task<(ExcelWorkbookInfo Book, ExcelSheetInfo[] Sheets)> WorkbookMapAsync(string workbookId, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithBook<(ExcelWorkbookInfo Book, ExcelSheetInfo[] Sheets)>(workbookId, book =>
        {
            dynamic sheets = book.Worksheets;
            try
            {
                var result = new List<ExcelSheetInfo>();
                for (var i = 1; i <= (int)sheets.Count; i++)
                {
                    dynamic sheet = sheets.Item(i);
                    try
                    {
                        dynamic used = sheet.UsedRange;
                        try { result.Add(new(SheetId((object)book, (object)sheet), (string)sheet.Name, i,
                            (string)used.Address[false, false], (int)sheet.Visible == -1,
                            (bool)sheet.ProtectContents)); }
                        finally { Release(used); }
                    }
                    finally { Release(sheet); }
                }
                return (DescribeBook((object)book), result.ToArray());
            }
            finally { Release(sheets); }
        }), token);

    public Task<(ExcelWorkbookInfo Book, string WorksheetId, string RangeRef, ExcelCellData Data)> ReadRangeAsync(
        string worksheetId, ExcelRangeRef address, bool formats, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithSheet<(ExcelWorkbookInfo Book, string WorksheetId, string RangeRef, ExcelCellData Data)>(worksheetId, (book, sheet) =>
        {
            dynamic range = sheet.Range[address.Address];
            try
            {
                ExcelCellData data = ReadData((object)range, address.Rows, address.Columns, formats);
                return (DescribeBook((object)book), worksheetId, address.Address, data);
            }
            finally { Release(range); }
        }), token);

    public Task<(ExcelWorkbookInfo Book, ExcelCellData Data, bool Protected, bool Merged, bool ArrayFormula, bool Spill)>
        InspectEditRangeAsync(string worksheetId, ExcelRangeRef address, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithSheet<(ExcelWorkbookInfo Book, ExcelCellData Data, bool Protected, bool Merged, bool ArrayFormula, bool Spill)>(worksheetId, (book, sheet) =>
        {
            dynamic range = sheet.Range[address.Address];
            try
            {
                var protectedSheet = (bool)sheet.ProtectContents;
                var merged = IsTrueOrUnknown((object?)range.MergeCells);
                var arrayFormula = IsTrueOrUnknown((object?)range.HasArray);
                var spill = false;
                try { spill = IsTrueOrUnknown((object?)range.HasSpill); }
                catch (COMException) { }
                catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                return (DescribeBook((object)book), ReadData((object)range, address.Rows, address.Columns, true),
                    protectedSheet, merged, arrayFormula, spill);
            }
            finally { Release(range); }
        }), token);

    public Task<string> SaveBackupAsync(string workbookId, string directory, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithBook<string>(workbookId, book =>
        {
            var info = DescribeBook((object)book);
            if (info.FullName is null)
                throw new ExcelDomainException("STRUCTURAL_CHANGE_REQUIRES_BACKUP", "Save the workbook before creating a backup.");
            Directory.CreateDirectory(directory);
            var extension = Path.GetExtension(info.FullName);
            var path = Path.Combine(directory, "excel-backup-" + Guid.NewGuid().ToString("N") + extension);
            dynamic app = book.Application;
            object oldEvents = app.EnableEvents;
            try
            {
                app.EnableEvents = false;
                book.SaveCopyAs(path);
                StorePermissions.ProtectFile(path);
            }
            finally { app.EnableEvents = oldEvents; }
            return path;
        }), token);

    public Task<ExcelCommitResult> ApplyAsync(string workbookId, string expectedRevision, string calculationPolicy, IReadOnlyList<ExcelWrite> writes,
        CancellationToken token) => dispatcher.InvokeAsync(() => WithBook<ExcelCommitResult>(workbookId, book =>
        {
            if ((bool)book.ReadOnly) throw new ExcelDomainException("WORKBOOK_READ_ONLY", "The workbook is read-only.");
            if (DescribeBook((object)book).WorkbookRevision != expectedRevision)
                throw new ExcelDomainException("WORKBOOK_CHANGED", "The workbook changed before commit.");
            foreach (var write in writes)
            {
                WithSheetInBook((object)book, write.WorksheetId, sheet =>
                {
                    dynamic range = sheet.Range[write.Range.Address];
                    try
                    {
                        if ((bool)sheet.ProtectContents) throw new ExcelDomainException("SHEET_PROTECTED", "The worksheet is protected.");
                        if (IsTrueOrUnknown((object?)range.MergeCells)) throw new ExcelDomainException("MERGED_RANGE_CONFLICT", "Merged cells are not supported.");
                        if (IsTrueOrUnknown((object?)range.HasArray)) throw new ExcelDomainException("ARRAY_FORMULA_CONFLICT", "Array formulas are not supported.");
                        try { if (IsTrueOrUnknown((object?)range.HasSpill)) throw new ExcelDomainException("SPILL_RANGE_CONFLICT", "Spill ranges are not supported."); }
                        catch (COMException) { }
                        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                        var current = ReadData((object)range, write.Range.Rows, write.Range.Columns, false);
                        if (current.RangeHash != write.OldData.RangeHash)
                            throw new ExcelDomainException("RANGE_CHANGED", "A target range changed immediately before commit.");
                        return true;
                    }
                    finally { Release(range); }
                });
            }
            dynamic app = book.Application;
            object calculation = app.Calculation;
            object screenUpdating = app.ScreenUpdating;
            object enableEvents = app.EnableEvents;
            var applied = new List<ExcelWrite>();
            var actualRanges = new List<ExcelCellData>();
            try
            {
                app.ScreenUpdating = false;
                app.EnableEvents = false;
                app.Calculation = -4135; // xlCalculationManual
                foreach (var write in writes)
                {
                    WithSheetInBook((object)book, write.WorksheetId, sheet =>
                    {
                        dynamic range = sheet.Range[write.Range.Address];
                        try
                        {
                            if ((bool)sheet.ProtectContents || IsTrueOrUnknown((object?)range.MergeCells) ||
                                IsTrueOrUnknown((object?)range.HasArray))
                                throw new ExcelDomainException("RANGE_CHANGED", "The target range is no longer safe to edit.");
                            try { if (IsTrueOrUnknown((object?)range.HasSpill)) throw new ExcelDomainException("SPILL_RANGE_CONFLICT", "Spill ranges are not supported."); }
                            catch (COMException) { }
                            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                            applied.Add(write); // A failing COM setter may have already changed part of its range.
                            if (write.Formulas) range.FormulaR1C1 = ToComArray(write.NewData);
                            else range.Value2 = ToComArray(write.NewData);
                            var actual = ReadData((object)range, write.Range.Rows, write.Range.Columns, false);
                            var actualCells = write.Formulas ? actual.FormulasR1C1 : actual.Values;
                            if (!EqualCells(actualCells, write.NewData))
                                throw new ExcelDomainException("COMMIT_FAILED", "Excel did not retain all requested cells.");
                            actualRanges.Add(actual);
                            return true;
                        }
                        finally { Release(range); }
                    });
                }
                if (calculationPolicy == "affected")
                    foreach (var write in writes)
                        WithSheetInBook((object)book, write.WorksheetId, sheet =>
                        {
                            dynamic range = sheet.Range[write.Range.Address];
                            try { range.Calculate(); return true; }
                            finally { Release(range); }
                        });
                else if (calculationPolicy == "worksheet")
                    foreach (var id in writes.Select(item => item.WorksheetId).Distinct(StringComparer.Ordinal))
                        WithSheetInBook((object)book, id, sheet => { sheet.Calculate(); return true; });
                else if (calculationPolicy == "workbook")
                {
                    dynamic sheets = book.Worksheets;
                    try
                    {
                        for (var i = 1; i <= (int)sheets.Count; i++)
                        {
                            dynamic sheet = sheets.Item(i);
                            try { sheet.Calculate(); }
                            finally { Release(sheet); }
                        }
                    }
                    finally { Release(sheets); }
                }
                for (var i = 0; i < writes.Count; i++)
                {
                    var write = writes[i];
                    actualRanges[i] = WithSheetInBook((object)book, write.WorksheetId, sheet =>
                    {
                        dynamic range = sheet.Range[write.Range.Address];
                        try { return ReadData((object)range, write.Range.Rows, write.Range.Columns, false); }
                        finally { Release(range); }
                    });
                }
                return new(DescribeBook((object)book), actualRanges.ToArray());
            }
            catch (Exception error)
            {
                var failed = new List<string>();
                for (var i = applied.Count - 1; i >= 0; i--)
                {
                    var write = applied[i];
                    try
                    {
                        WithSheetInBook((object)book, write.WorksheetId, sheet =>
                        {
                            dynamic range = sheet.Range[write.Range.Address];
                            try
                            {
                                range.FormulaR1C1 = ToComArray(write.OldData.FormulasR1C1);
                                return true;
                            }
                            finally { Release(range); }
                        });
                    }
                    catch (Exception) { failed.Add(write.WorksheetId + "!" + write.Range.Address); }
                }
                if (failed.Count != 0)
                    throw new ExcelDomainException("PARTIAL_COMMIT", "Recovery failed for " + string.Join(", ", failed));
                throw new ExcelDomainException("COMMIT_FAILED", "The edit failed and applied ranges were restored: " + error.Message);
            }
            finally
            {
                try { app.Calculation = calculation; } catch (COMException) { }
                try { app.ScreenUpdating = screenUpdating; } catch (COMException) { }
                try { app.EnableEvents = enableEvents; } catch (COMException) { }
                // The outer WithApplication call owns the application RCW.
            }
        }), token);

    internal sealed record ExcelWrite(string WorksheetId, ExcelRangeRef Range, object?[][] NewData,
        bool Formulas, ExcelCellData OldData);

    private T WithApplication<T>(Func<dynamic, T> action)
    {
        object? instance = null;
        try
        {
            var hr = CLSIDFromProgID("Excel.Application", out var clsid);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            hr = GetActiveObject(ref clsid, IntPtr.Zero, out instance);
            if (hr < 0) throw new ExcelDomainException("EXCEL_NOT_RUNNING", "Open classic Microsoft Excel first.");
            return action((dynamic)instance);
        }
        finally { Release(instance); }
    }

    private T WithBook<T>(string id, Func<dynamic, T> action) => WithApplication(app =>
    {
        dynamic books = app.Workbooks;
        try
        {
            for (var i = 1; i <= (int)books.Count; i++)
            {
                dynamic book = books.Item(i);
                try { if (BookId(book) == id) return action(book); }
                finally { Release(book); }
            }
            throw new ExcelDomainException("WORKBOOK_NOT_FOUND", "The workbook is no longer open.");
        }
        finally { Release(books); }
    });

    private T WithSheet<T>(string id, Func<dynamic, dynamic, T> action) => WithApplication(app =>
    {
        dynamic books = app.Workbooks;
        try
        {
            for (var i = 1; i <= (int)books.Count; i++)
            {
                dynamic book = books.Item(i);
                try
                {
                    var result = WithSheetInBook((object)book, id, sheet => action(book, sheet), false);
                    if (result.Found) return result.Value!;
                }
                finally { Release(book); }
            }
            throw new ExcelDomainException("WORKSHEET_NOT_FOUND", "The worksheet is no longer open.");
        }
        finally { Release(books); }
    });

    private T WithSheetInBook<T>(dynamic book, string id, Func<dynamic, T> action) =>
        WithSheetInBook(book, id, action, true).Value!;

    private (bool Found, T? Value) WithSheetInBook<T>(dynamic book, string id, Func<dynamic, T> action, bool fail)
    {
        dynamic sheets = book.Worksheets;
        try
        {
            for (var i = 1; i <= (int)sheets.Count; i++)
            {
                dynamic sheet = sheets.Item(i);
                try { if (SheetId((object)book, (object)sheet) == id) return (true, action(sheet)); }
                finally { Release(sheet); }
            }
            if (fail) throw new ExcelDomainException("WORKSHEET_NOT_FOUND", "The worksheet is no longer open.");
            return (false, default);
        }
        finally { Release(sheets); }
    }

    private ExcelWorkbookInfo DescribeBook(dynamic book)
    {
        var name = (string)book.Name;
        var fullName = (string)book.FullName;
        var saved = (bool)book.Saved;
        var readOnly = (bool)book.ReadOnly;
        dynamic windows = book.Windows;
        var visible = false;
        try
        {
            for (var i = 1; i <= (int)windows.Count; i++)
            {
                dynamic window = windows.Item(i);
                try { if ((bool)window.Visible) visible = true; }
                finally { Release(window); }
            }
        }
        finally { Release(windows); }
        dynamic sheets = book.Worksheets;
        int sheetCount;
        try { sheetCount = (int)sheets.Count; }
        finally { Release(sheets); }
        var stamp = File.Exists(fullName) ? File.GetLastWriteTimeUtc(fullName).Ticks.ToString() : "unsaved";
        var revision = Hash($"{BookId((object)book)}|{fullName}|{stamp}|{saved}|{sheetCount}");
        return new(BookId((object)book), name, File.Exists(fullName) ? fullName : null, saved, readOnly, visible, revision, sheetCount);
    }

    private string BookId(dynamic book)
    {
        var fullName = (string)book.FullName;
        return "wb_" + Hash(File.Exists(fullName) ? Path.GetFullPath(fullName).ToUpperInvariant() :
            _session + "|" + (string)book.Name);
    }
    private string SheetId(dynamic book, dynamic sheet) => BookId((object)book) + "_" + Hash((string)sheet.CodeName);

    private static ExcelCellData ReadData(dynamic range, int rows, int columns, bool formats)
    {
        object?[][] values = Normalize((object?)range.Value2, rows, columns);
        object?[][] formulas = Normalize((object?)range.FormulaR1C1, rows, columns);
        object?[][]? numberFormats = formats ? Normalize((object?)range.NumberFormat, rows, columns) : null;
        return new(values, formulas, numberFormats, Hash(JsonSerializer.Serialize(new { values, formulas })));
    }

    private static object?[][] Normalize(object? source, int rows, int columns)
    {
        if (source is Array array && array.Rank == 2)
        {
            var result = new object?[rows][];
            var lowerRow = array.GetLowerBound(0);
            var lowerColumn = array.GetLowerBound(1);
            for (var row = 0; row < rows; row++)
            {
                result[row] = new object?[columns];
                for (var column = 0; column < columns; column++)
                    result[row][column] = array.GetValue(row + lowerRow, column + lowerColumn);
            }
            return result;
        }
        return Enumerable.Range(0, rows).Select(_ => Enumerable.Repeat(source, columns).ToArray()).ToArray();
    }

    private static object ToComArray(object?[][] data)
    {
        if (data.Length == 1 && data[0].Length == 1) return data[0][0]!;
        var array = new object?[data.Length, data[0].Length];
        for (var row = 0; row < data.Length; row++)
            for (var column = 0; column < data[row].Length; column++) array[row, column] = data[row][column];
        return array;
    }

    private static bool EqualCells(object?[][] left, object?[][] right)
    {
        if (left.Length != right.Length) return false;
        for (var row = 0; row < left.Length; row++)
        {
            if (left[row].Length != right[row].Length) return false;
            for (var column = 0; column < left[row].Length; column++)
            {
                var a = left[row][column]; var b = right[row][column];
                if (a is IConvertible && b is IConvertible && a is not string && b is not string)
                {
                    if (Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture) !=
                        Convert.ToString(b, System.Globalization.CultureInfo.InvariantCulture)) return false;
                }
                else if (!Equals(a, b)) return false;
            }
        }
        return true;
    }

    private static bool IsTrueOrUnknown(object? value) => value is not bool boolean || boolean;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
    private static void Release(object? value)
    { if (OperatingSystem.IsWindows() && value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int CLSIDFromProgID(string progId, out Guid clsid);
    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object instance);
}
