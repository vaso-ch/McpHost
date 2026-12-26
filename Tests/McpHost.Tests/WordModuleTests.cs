using System.Text.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using McpHost.Core.Modules;
using McpHost.Core.Word;
using Xunit;

namespace McpHost.Tests;

public sealed class WordModuleTests
{
    [Fact]
    public async Task StaMessageWaitHasUnsignedReturnAndRunsAfterIdle()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var name in new[] { "Word", "Excel" })
        {
            var type = typeof(WordStaDispatcher).Assembly.GetType($"McpHost.Core.{name}.{name}StaDispatcher")!;
            var wait = type.GetMethod("MsgWaitForMultipleObjectsEx", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.Equal(typeof(uint), wait.ReturnType);
            Assert.Empty(wait.ReturnParameter.GetCustomAttributes(typeof(MarshalAsAttribute), false));
        }

        using var dispatcher = new WordStaDispatcher();
        Assert.Equal(ApartmentState.STA,
            await dispatcher.InvokeAsync(() => Thread.CurrentThread.GetApartmentState(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(100);
        Assert.Equal(42, await dispatcher.InvokeAsync(() => 42, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)));

        var excel = new McpHost.Core.Modules.ExcelModule();
        await excel.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await excel.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void SearchListsArePagedFromDiskAndOwnedByClient()
    {
        var directory = Path.Combine(Path.GetTempPath(), "McpHostWordTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new WordResultListStore();
            var anchor = new WordAnchor("doc_123", 1, 0, 4, "abcd", "", "", []);
            var hits = Enumerable.Range(0, 1000).Select(index =>
                new WordSearchHit(anchor with { RangeStart = index, RangeEnd = index + 4 }, "Hit " + index)).ToArray();
            var info = store.Create("client-a", directory, "doc_123", "revision", "results", hits, false,
                new WordSearchOptions("test", false, false, false, 1000));
            Assert.Single(Directory.GetFiles(directory, "*.jsonl"));
            Assert.Equal("Hit 0", store.Page("client-a", info.ListId, 0, 20).Items[0].Snippet);
            Assert.Equal("Hit 999", store.Item("client-a", info.ListId, 999).Snippet);
            Assert.Throws<WordDomainException>(() => store.Page("client-b", info.ListId, 0, 1));
            Assert.True(store.Close("client-a", info.ListId));
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void ModuleRejectsIncompleteAnchorsAndAdvertisesOnlyImplementedEdits()
    {
        var module = new WordModule();
        Assert.False(module.ValidateArguments("word_get_range", JsonDocument.Parse("""{"anchor":{"documentId":"doc_123"}}""").RootElement));
        var names = module.Tools.Select(tool => tool.Name).ToArray();
        Assert.Contains("word_search", names);
        Assert.Contains("word_edit_preview", names);
        Assert.DoesNotContain("word_revision_accept", names);
        Assert.DoesNotContain("word_edit_table", names);
    }
}
