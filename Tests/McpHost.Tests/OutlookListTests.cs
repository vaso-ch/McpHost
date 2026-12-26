using McpHost.Core.Outlook;
using Xunit;

namespace McpHost.Tests;

public sealed class OutlookListTests
{
    [Fact]
    public void HundredThousandRowsRemainPagedAndNavigable()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new OutlookMessageListStore(root, new OutlookListOptions { MaxStorageBytes = 256L * 1024 * 1024 });
            var info = store.Create("client-a", Query(), Rows(100_000));
            Assert.Equal(100_000, info.Count);
            Assert.False(info.Partial);
            Assert.Equal(1000, Directory.GetFiles(Path.Combine(root, "outlook-list-" + info.ListId), "*.jsonl").Length);
            var first = store.Page("client-a", info.ListId, 0, 50);
            Assert.Equal("000000", first.Items[0].Reference.EntryId);
            var second = store.Page("client-a", info.ListId, 0, 50, first.NextCursor);
            Assert.Equal(50, second.Offset);
            Assert.Equal("000050", second.Items[0].Reference.EntryId);
            Assert.NotNull(second.PreviousCursor);
            var previous = store.Page("client-a", info.ListId, 0, 50, second.PreviousCursor);
            Assert.Equal(0, previous.Offset);
            Assert.Equal("099999", store.Item("client-a", info.ListId, 99_999).Reference.EntryId);
            Assert.Throws<OutlookListException>(() => store.Page("client-b", info.ListId, 0, 1));
            Assert.True(store.Close("client-a", info.ListId));
            Assert.Empty(Directory.GetDirectories(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ColdAndExpiredListsKeepOnlyDiskPagesThenDisappear()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        var clock = new Clock();
        try
        {
            using var store = new OutlookMessageListStore(root, time: clock);
            var info = store.Create("owner", Query(), Rows(201));
            var directory = Path.Combine(root, "outlook-list-" + info.ListId);
            clock.Advance(TimeSpan.FromMinutes(11));
            store.Sweep();
            Assert.Equal(3, Directory.GetFiles(directory, "*.jsonl").Length);
            Assert.Single(store.Page("owner", info.ListId, 200, 20).Items);
            clock.Advance(TimeSpan.FromHours(5));
            Assert.Equal(OutlookListError.Expired,
                Assert.Throws<OutlookListException>(() => store.Page("owner", info.ListId, 0, 1)).Code);
            Assert.False(Directory.Exists(directory));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void DaslEscapesQuotesAndRejectsUnsupportedBodyScanning()
    {
        var query = Query() with
        {
            Subject = "can't \"stop\"", Text = "team's report", TextFields = ["subject", "body"],
            DateFrom = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.FromHours(3))
        };
        var filter = OutlookComBackend.BuildFilter(query, DateTimeOffset.UtcNow);
        Assert.Contains("can''t \"\"stop\"\"", filter);
        Assert.Contains("team''s report", filter);
        Assert.Contains("2026-10-01T05:00:00Z", filter);
        Assert.Throws<OutlookComException>(() => OutlookComBackend.BuildFilter(query with { TextMode = "contains" }, DateTimeOffset.UtcNow));
        Assert.Throws<OutlookComException>(() => OutlookComBackend.BuildFilter(query with { IncludeSubfolders = true }, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void QuotaRejectsWithoutEvictingActiveList()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new OutlookMessageListStore(root, new OutlookListOptions { MaxLists = 1 });
            var first = store.Create("owner", Query(), Rows(1));
            Assert.Equal(OutlookListError.StorageLimit,
                Assert.Throws<OutlookListException>(() => store.Create("owner", Query(), Rows(1))).Code);
            Assert.Single(store.Page("owner", first.ListId, 0, 10).Items);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void StartupDeletesExpiredOrphanFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        var orphan = Path.Combine(root, "outlook-list-orphan");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "00000000.jsonl"), "orphan");
        Directory.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-6));
        try
        {
            using var store = new OutlookMessageListStore(root);
            Assert.False(Directory.Exists(orphan));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RefreshNewMergesOverlapAndRejectsOldCursor()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new OutlookMessageListStore(root);
            var initial = store.Create("owner", Query(), [Row("a", 3, 1), Row("b", 2, 1)]);
            var oldCursor = store.Page("owner", initial.ListId, 0, 1).NextCursor!;
            Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(3), store.RefreshSnapshot("owner", initial.ListId).Watermark);
            var result = store.Refresh("owner", initial.ListId, "new",
                [Row("c", 4, 1), Row("a", 3, 2)], 10);
            Assert.Equal(1, result.AddedCount);
            Assert.Equal(1, result.UpdatedCount);
            Assert.Equal(0, result.RemovedCount);
            Assert.Equal("c", Assert.Single(result.AddedItems).RowKey);
            Assert.Equal(2, result.List.ListRevision);
            Assert.Equal(["c", "a", "b"], store.Page("owner", initial.ListId, 0, 10).Items.Select(x => x.RowKey));
            var stale = store.Page("owner", initial.ListId, 0, 1, oldCursor);
            Assert.True(stale.CursorStale);
            Assert.Equal("a", Assert.Single(stale.Items).RowKey);
            Assert.False(store.Page("owner", initial.ListId, 0, 1, stale.CurrentCursor).CursorStale);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(4), store.RefreshSnapshot("owner", initial.ListId).Watermark);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RefreshReconcileAddsUpdatesAndRemoves()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new OutlookMessageListStore(root);
            var initial = store.Create("owner", Query(), [Row("a", 3, 1), Row("b", 2, 1)]);
            var result = store.Refresh("owner", initial.ListId, "reconcile",
                [Row("c", 4, 1), Row("b", 2, 2)], 10);
            Assert.Equal((1, 1, 1), (result.AddedCount, result.UpdatedCount, result.RemovedCount));
            Assert.Equal(["c", "b"], store.Page("owner", initial.ListId, 0, 10).Items.Select(x => x.RowKey));
            Assert.Single(Directory.GetDirectories(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RefreshNewDoesNotDropOldRowsAtResultLimit()
    {
        var root = Path.Combine(Path.GetTempPath(), "McpHostOutlookTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new OutlookMessageListStore(root, new OutlookListOptions { MaxItems = 2 });
            var initial = store.Create("owner", Query(), [Row("a", 3, 1), Row("b", 2, 1)]);
            Assert.Equal(OutlookListError.ResultLimit,
                Assert.Throws<OutlookListException>(() => store.Refresh("owner", initial.ListId, "new", [Row("c", 4, 1)], 10)).Code);
            Assert.Equal(["a", "b"], store.Page("owner", initial.ListId, 0, 10).Items.Select(x => x.RowKey));
            Assert.Equal(1, store.Page("owner", initial.ListId, 0, 10).ListRevision);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static OutlookSearchQuery Query() => new([], false, null, [], "phrase", null, null, null, null,
        null, null, null, null, [], null, null, null, "receivedTime desc", null, 50, 100_000, false);

    private static OutlookMessageRow Row(string id, int day, int version) => new(id,
        new OutlookMessageRef("store", id, "folder", "IPM.Note", DateTimeOffset.UnixEpoch.AddMinutes(version)),
        DateTimeOffset.UnixEpoch.AddDays(day), "sender", "subject", "", false, false, 1, 0, [], null);

    private static IEnumerable<OutlookMessageRow> Rows(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var id = i.ToString("D6");
            var reference = new OutlookMessageRef("store", id, "folder", "IPM.Note", DateTimeOffset.UnixEpoch);
            yield return new(id, reference, DateTimeOffset.UnixEpoch, "sender", "subject", "", false, false, 1, 0, [], null);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now += value;
    }
}
