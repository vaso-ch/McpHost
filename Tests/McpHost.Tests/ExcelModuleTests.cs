using System.Text.Json;
using McpHost.Core.Excel;
using McpHost.Core.Modules;
using Xunit;

namespace McpHost.Tests;

public sealed class ExcelModuleTests
{
    [Theory]
    [InlineData("A1", "A1:A1", 1)]
    [InlineData("$B$2:D10", "B2:D10", 27)]
    [InlineData("XFD1048576", "XFD1048576:XFD1048576", 1)]
    public void A1RangesHaveCorrectBounds(string input, string canonical, long cells)
    {
        Assert.True(ExcelRangeRef.TryParse(input, out var range));
        Assert.Equal(canonical, range.Address);
        Assert.Equal(cells, range.Cells);
    }

    [Theory]
    [InlineData("A0")]
    [InlineData("XFE1")]
    [InlineData("A1048577")]
    [InlineData("B2:A1")]
    [InlineData("A:A")]
    [InlineData("Sheet1!A1")]
    public void InvalidAndUnboundedRangesAreRejected(string input)
        => Assert.False(ExcelRangeRef.TryParse(input, out _));

    [Fact]
    public void ModuleAdvertisesOnlyImplementedTools()
    {
        var module = new ExcelModule();
        var names = module.Tools.Select(tool => tool.Name).ToArray();
        Assert.Contains("excel_get_range", names);
        Assert.Contains("excel_edit_preview", names);
        Assert.DoesNotContain("excel_search", names);
        Assert.DoesNotContain("excel_edit_sheet", names);
        Assert.All(names, name => Assert.StartsWith("excel_", name));
        Assert.False(module.ValidateArguments("excel_edit_commit", JsonDocument.Parse("""{"editId":"abc"}""").RootElement));
    }
}
