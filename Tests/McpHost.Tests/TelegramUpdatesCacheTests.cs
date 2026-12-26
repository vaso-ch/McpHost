using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed class TelegramUpdatesCacheTests
{
    [Fact]
    public async Task Fetches_only_on_demand_and_deduplicates_cached_updates()
    {
        var calls = new List<long>();
        var cache = new TelegramUpdatesCache<string>(new TelegramApiGate(), (offset, _) =>
        {
            calls.Add(offset);
            IReadOnlyList<TelegramUpdate<string>> updates = offset == 1
                ? [new(2, "second"), new(1, "first"), new(2, "duplicate")]
                : [new(2, "duplicate"), new(3, "third")];
            return Task.FromResult(updates);
        });

        Assert.Empty(calls);
        var first = await cache.GetAsync(limit: 2);
        Assert.True(first.IsSuccess);
        Assert.Equal([1L, 2L], first.Value!.Updates.Select(item => item.UpdateId));
        Assert.Equal("second", first.Value.Updates[1].Payload);
        Assert.Equal(2, first.Value.NextAfterId);
        Assert.Equal([1L], calls);

        Assert.False(await cache.AcknowledgeThroughAsync(4));
        Assert.True(await cache.AcknowledgeThroughAsync(2));
        var second = await cache.GetAsync(afterId: first.Value.NextAfterId);
        Assert.True(second.IsSuccess);
        Assert.Equal([3L], second.Value!.Updates.Select(item => item.UpdateId));
        Assert.Equal([1L, 3L], calls);
    }

    [Fact]
    public async Task Cache_expires_after_24_hours_without_access()
    {
        var now = DateTimeOffset.Parse("2026-10-05T10:00:00Z");
        var offsets = new List<long>();
        var cache = new TelegramUpdatesCache<string>(new TelegramApiGate(), (offset, _) =>
        {
            offsets.Add(offset);
            IReadOnlyList<TelegramUpdate<string>> updates = offsets.Count == 1
                ? [new(5, "before")]
                : [];
            return Task.FromResult(updates);
        }, () => now);

        Assert.True((await cache.GetAsync()).IsSuccess);
        now += TimeSpan.FromHours(23);
        Assert.Single((await cache.GetAsync()).Value!.Updates);
        now += TimeSpan.FromHours(24);
        var afterExpiry = await cache.GetAsync();

        Assert.True(afterExpiry.IsSuccess);
        Assert.Equal([1L, 1L, 1L], offsets);
        Assert.Empty(afterExpiry.Value!.Updates);
    }

    [Fact]
    public async Task Fetch_waits_for_the_shared_telegram_gate()
    {
        var gate = new TelegramApiGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = gate.ExecuteAsync(async _ =>
        {
            started.SetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        var called = false;
        var cache = new TelegramUpdatesCache<string>(gate, (offset, _) =>
        {
            called = true;
            IReadOnlyList<TelegramUpdate<string>> updates = [new(offset, "value")];
            return Task.FromResult(updates);
        });
        var pending = cache.GetAsync();
        await SpinWaitAsync(() => gate.Status.QueueDepth == 1);
        Assert.False(called);

        release.SetResult();
        Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.True(called);
        Assert.True((await active).IsSuccess);
    }

    [Fact]
    public async Task Failed_fetch_does_not_advance_offset_or_expose_exception()
    {
        var offsets = new List<long>();
        var failure = false;
        var cache = new TelegramUpdatesCache<string>(new TelegramApiGate(), (offset, _) =>
        {
            offsets.Add(offset);
            if (failure) throw new TimeoutException("SYNTH_SECRET_UPDATE_PAYLOAD");
            IReadOnlyList<TelegramUpdate<string>> updates = [new(offset, "SYNTH_SECRET_UPDATE_PAYLOAD")];
            return Task.FromResult(updates);
        });
        var first = await cache.GetAsync();
        Assert.True(first.IsSuccess);
        Assert.DoesNotContain("SYNTH_SECRET_UPDATE_PAYLOAD", first.Value!.ToString());
        Assert.DoesNotContain("SYNTH_SECRET_UPDATE_PAYLOAD", first.Value.Updates[0].ToString());
        Assert.True(await cache.AcknowledgeThroughAsync(1));
        failure = true;
        var result = await cache.GetAsync();
        Assert.Equal(TelegramApiError.Timeout, result.Error);
        Assert.DoesNotContain("SYNTH_SECRET_UPDATE_PAYLOAD", result.ToString());
        failure = false;
        Assert.True((await cache.GetAsync()).IsSuccess);
        Assert.Equal([1L, 2L, 2L], offsets);
    }

    private static async Task SpinWaitAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < until);
            await Task.Delay(10);
        }
    }
}
