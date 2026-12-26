using System.Text;
using McpHost.Core.Diagnostics;
using Xunit;

namespace McpHost.Tests;

public sealed class McpTrafficStoreTests
{
    [Fact]
    public void Telegram_tool_request_and_response_are_kept_in_traffic_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "McpTrafficTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpTrafficStore(directory);
            using var output = new MemoryStream();
            using var capture = store.BeginCapture(output)!;
            var response = "{\"result\":{\"text\":\"private message\"}}";
            capture.Write(Encoding.UTF8.GetBytes(response));
            Assert.Equal(response, Encoding.UTF8.GetString(output.ToArray()));
            var request = "{\"params\":{\"arguments\":{\"query\":\"private search\"}}}";
            Assert.True(store.Append("client", "tools/call", "telegram_user_search_messages",
                request, 200, capture));
            var detail = store.Get(Assert.Single(store.List(0, 10).Items).Id)!;
            Assert.Equal(request, detail.Request);
            Assert.Equal(response, detail.Response);
            var stored = string.Join(" ", Directory.EnumerateFiles(
                Path.Combine(directory, "mcp-traffic"), "*.txt", SearchOption.AllDirectories)
                .Select(File.ReadAllText));
            Assert.Contains("private search", stored, StringComparison.Ordinal);
            Assert.Contains("private message", stored, StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void RecordsPayloadsAndExpiresAfterTwentyFourHours()
    {
        var directory = Path.Combine(Path.GetTempPath(), "McpTrafficTest-" + Guid.NewGuid().ToString("N"));
        var clock = new Clock();
        try
        {
            var store = new McpTrafficStore(directory, clock);
            Assert.True(store.Available);
            using var output = new MemoryStream();
            using var capture = store.BeginCapture(output)!;
            var response = """{"jsonrpc":"2.0","result":{"structuredContent":{"summary":"Two items"}}}""";
            var bytes = Encoding.UTF8.GetBytes(response);
            capture.Write(bytes);
            Assert.Equal(response, Encoding.UTF8.GetString(output.ToArray()));
            Assert.True(store.Append("client", "tools/call", "demo.list_items", """{"limit":2}""", 200, capture));
            var entry = Assert.Single(store.List(0, 50).Items);
            Assert.Equal("Two items", entry.ResultSummary);
            var detail = store.Get(entry.Id)!;
            Assert.Equal("""{"limit":2}""", detail.Request);
            Assert.Equal(response, detail.Response);
            var reopened = new McpTrafficStore(directory, clock);
            Assert.Equal(response, reopened.Get(entry.Id)?.Response);
            clock.Advance(TimeSpan.FromHours(25));
            store.Cleanup();
            Assert.Empty(store.List(0, 50).Items);
            Assert.Null(store.Get(entry.Id));
            Assert.Empty(Directory.GetDirectories(Path.Combine(directory, "mcp-traffic")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void PrunesExpiredRecordsWithinCurrentHalfHourBucket()
    {
        var directory = Path.Combine(Path.GetTempPath(), "McpTrafficTest-" + Guid.NewGuid().ToString("N"));
        var clock = new Clock(new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var store = new McpTrafficStore(directory, clock);
            string Add()
            {
                using var output = new MemoryStream();
                using var capture = store.BeginCapture(output)!;
                capture.Write(Encoding.UTF8.GetBytes("{}"));
                Assert.True(store.Append("client", "tools/list", "", "{}", 200, capture));
                return store.List(0, 1).Items[0].Id;
            }
            var first = Add();
            clock.Advance(TimeSpan.FromMinutes(31));
            var second = Add();
            clock.Advance(TimeSpan.FromHours(23.5));
            store.Cleanup();
            Assert.Null(store.Get(first));
            Assert.NotNull(store.Get(second));
            Assert.False(File.Exists(Path.Combine(directory, "mcp-traffic", first[..12], first + ".response.txt")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private sealed class Clock(DateTimeOffset? initial = null) : TimeProvider
    {
        private DateTimeOffset _now = initial ?? DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
