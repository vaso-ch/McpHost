using System.Text.RegularExpressions;

namespace McpHost.Core.Excel;

public readonly record struct ExcelRangeRef(int FirstRow, int FirstColumn, int LastRow, int LastColumn)
{
    private static readonly Regex Pattern = new("^\\$?([A-Za-z]{1,3})\\$?([1-9][0-9]{0,6})(?::\\$?([A-Za-z]{1,3})\\$?([1-9][0-9]{0,6}))?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    public int Rows => LastRow - FirstRow + 1;
    public int Columns => LastColumn - FirstColumn + 1;
    public long Cells => (long)Rows * Columns;
    public string Address => $"{ColumnName(FirstColumn)}{FirstRow}:{ColumnName(LastColumn)}{LastRow}";

    public static bool TryParse(string? address, out ExcelRangeRef range)
    {
        range = default;
        if (address is null) return false;
        var match = Pattern.Match(address);
        if (!match.Success) return false;
        var firstColumn = ColumnNumber(match.Groups[1].Value);
        var firstRow = int.Parse(match.Groups[2].Value);
        var lastColumn = match.Groups[3].Success ? ColumnNumber(match.Groups[3].Value) : firstColumn;
        var lastRow = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : firstRow;
        if (firstColumn is < 1 or > 16384 || lastColumn is < 1 or > 16384 ||
            firstRow is < 1 or > 1048576 || lastRow is < 1 or > 1048576 ||
            firstColumn > lastColumn || firstRow > lastRow) return false;
        range = new(firstRow, firstColumn, lastRow, lastColumn);
        return true;
    }

    private static int ColumnNumber(string name)
    {
        var result = 0;
        foreach (var character in name.ToUpperInvariant()) result = checked(result * 26 + character - 'A' + 1);
        return result;
    }

    private static string ColumnName(int number)
    {
        var value = "";
        while (number > 0) { number--; value = (char)('A' + number % 26) + value; number /= 26; }
        return value;
    }
}
