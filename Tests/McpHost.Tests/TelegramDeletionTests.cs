using McpHost.Core.Telegram;
using TL;
using Xunit;

namespace McpHost.Tests;

// Exercise the same preflight and batching as WTelegram, substituting only the RPCs.
public sealed class TelegramDeletionTests
{
    private static MessageBase Existing(int id, long peerId = 11) =>
        new Message { id = id, peer_id = new PeerUser { user_id = peerId } };

    private static Task<Messages_MessagesBase> Messages(IEnumerable<MessageBase> rows) =>
        Task.FromResult<Messages_MessagesBase>(new Messages_Messages { messages = rows.ToArray() });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_ids_skip_missing_even_if_telegram_rejects_a_whole_lookup(bool rejectLookup)
    {
        var ids = Enumerable.Range(1001, 4).ToArray();
        var calls = new List<int[]>();
        var receipt = await WTelegramConnectionFactory.DeleteBatchesAsync(new(new("user", 11), ids, false),
            batch =>
            {
                if (rejectLookup && batch.Contains(ids[0])) throw new RpcException(400, "MESSAGE_ID_INVALID");
                return Messages(batch.Select(id => id == ids[0] ? new MessageEmpty { id = id } : Existing(id)));
            },
            batch => { calls.Add(batch); return Task.FromResult(3); }, default);
        Assert.Equal(ids[1..], Assert.Single(calls));
        Assert.Equal("partial", receipt.Status);
        Assert.Equal(ids[1..], receipt.DeletedMessageIds);
        Assert.Equal(ids[..1], receipt.NotDeletedMessageIds);
        Assert.Empty(receipt.UncertainMessageIds);
        Assert.Empty(receipt.NotAttemptedMessageIds);
    }

    [Fact]
    public async Task Missing_or_foreign_ids_do_not_trigger_unsafe_deletes()
    {
        var deletes = 0;
        Task<int> Delete(int[] _) => Task.FromResult(++deletes);
        var missing = await WTelegramConnectionFactory.DeleteBatchesAsync(new(new("user", 11), [1, 2], false),
            _ => Messages([]), Delete, default);
        Assert.Equal("not_deleted", missing.Status);
        Assert.Equal(new[] { 1, 2 }, missing.NotDeletedMessageIds);
        await Assert.ThrowsAsync<TelegramPeerUnavailableException>(() =>
            WTelegramConnectionFactory.DeleteBatchesAsync(new(new("user", 11), Enumerable.Range(1, 101).ToArray(), false),
                batch => Messages(batch.Select(id => Existing(id, id == 101 ? 22 : 11))), Delete, default));
        Assert.Equal(0, deletes);
    }

    [Fact]
    public async Task Lost_second_delete_response_preserves_four_disjoint_id_sets_without_replay()
    {
        var attempts = 0;
        var receipt = await WTelegramConnectionFactory.DeleteBatchesAsync(
            new(new("user", 11), Enumerable.Range(1, 205).ToArray(), false),
            batch => Messages(batch.Where(id => id != 1).Select(id => Existing(id))),
            batch => ++attempts == 1 ? Task.FromResult(batch.Length) : throw new IOException(), default);
        Assert.Equal(2, attempts);
        Assert.Equal("OUTCOME_UNKNOWN", receipt.Status);
        Assert.Equal(new[] { 1 }, receipt.NotDeletedMessageIds);
        Assert.Equal(Enumerable.Range(2, 100), receipt.DeletedMessageIds);
        Assert.Equal(Enumerable.Range(102, 100), receipt.UncertainMessageIds);
        Assert.Equal(Enumerable.Range(202, 4), receipt.NotAttemptedMessageIds);
    }
}
