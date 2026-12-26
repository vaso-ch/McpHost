using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed partial class TelegramTests
{
    [Theory]
    [InlineData("Person", "sample_user", "Person · @sample_user")]
    [InlineData("Person", "@sample_user", "Person · @sample_user")]
    [InlineData("sample_user", "sample_user", "@sample_user")]
    [InlineData("Person", null, "Person")]
    public void User_alias_is_local_to_picker_and_preserves_id(string title, string? username, string expected)
    {
        var dialog = new TelegramDialogSummary(77, "user", title, 0) { Username = username };
        var user = TelegramBotPeer.FromDialog(dialog);
        Assert.NotNull(user);
        Assert.Equal(expected, user.DisplayName);
        Assert.Equal(77, user.Id);
        Assert.Equal(title, user.Title);
        Assert.DoesNotContain("Username", System.Text.Json.JsonSerializer.Serialize(dialog));
        Assert.DoesNotContain("Username", System.Text.Json.JsonSerializer.Serialize(user));
    }

    [Theory]
    [InlineData("user", 23, 23)]
    [InlineData("chat", 23, -23)]
    [InlineData("channel", 23, -1000000000023)]
    [InlineData("channel", 3000000000000, -4000000000000)]
    [InlineData("user", 1099511627775, 1099511627775)]
    public void Bot_picker_keeps_peer_namespaces_distinct(string type, long id, long expected)
    {
        var row = TelegramBotPeer.FromDialog(new(id, type, "Sample", 0));
        Assert.NotNull(row);
        Assert.Equal(expected, row.Id);
        Assert.Equal("Sample", row.Title);
    }

    [Theory]
    [InlineData("chat", 0)]
    [InlineData("user", -5)]
    [InlineData("secret", 1)]
    [InlineData("chat", 1000000000000)]
    [InlineData("channel", 1000000000000)]
    [InlineData("channel", long.MaxValue)]
    [InlineData("user", 1099511627776)]
    public void Bot_picker_rejects_invalid_peers_and_bots(string type, long id)
    {
        Assert.Null(TelegramBotPeer.FromDialog(new(id, type, "Invalid", 0)));
        Assert.Null(TelegramBotPeer.FromDialog(new(42, "user", "Bot", 0,
            new(new("user", 42), false, true, false, false, false, false, false))));
    }

    [Fact]
    public async Task Bot_picker_combines_contacts_and_all_dialog_pages_without_mutating_telegram()
    {
        var factory = new FakeFactory
        {
            AccountId = 123,
            BotContacts = [new(11, "Contact", TelegramBotPeerKind.User) { Username = "contact_alias" },
                new(500, "Without dialog", TelegramBotPeerKind.User), new(123, "Self", TelegramBotPeerKind.User)],
            MainDialogs = [..Enumerable.Range(1, 150).Select(i => new TelegramDialogSummary(i, "user", "Person", 0)),
                new(22, "chat", "Group", 0), new(33, "channel", "Supergroup", 0)]
        };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        var peers = new List<TelegramBotPeer>();
        await foreach (var page in TelegramBotPeer.ReadPagesAsync(manager, 123)) peers.AddRange(page);
        Assert.Equal(153, peers.Count);
        Assert.Equal("Contact · @contact_alias", peers.Single(p => p.Id == 11).DisplayName);
        Assert.Equal(153, peers.Select(p => p.Id).Distinct().Count());
        Assert.DoesNotContain(peers, p => p.Id == 123);
        Assert.Contains(peers, p => p.Id == 11 && p.Title == "Contact");
        Assert.Contains(peers, p => p.Id == 500);
        Assert.Contains(peers, p => p.Id == 150);
        Assert.Contains(peers, p => p.Id == -22 && p.Kind == TelegramBotPeerKind.Group);
        Assert.Contains(peers, p => p.Id == -1000000000033 && p.Kind == TelegramBotPeerKind.Supergroup);
        Assert.Contains(peers, p => p.Id == -1000000000044 && p.Kind == TelegramBotPeerKind.Channel);
        Assert.Equal([0, 0, 1], factory.ListQueries.Select(q => q.FolderId));
        Assert.Empty(factory.SendQueries);
        Assert.Empty(factory.DeleteQueries);
    }

    [Fact]
    public async Task Bot_picker_stops_before_next_page_on_account_change_or_cancellation()
    {
        var factory = new FakeFactory { AccountId = 123 };
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var pages = TelegramBotPeer.ReadPagesAsync(manager, 123).GetAsyncEnumerator();
        Assert.True(await pages.MoveNextAsync());
        factory.AccountId = 456;
        await Assert.ThrowsAsync<TelegramPeerUnavailableException>(async () => await pages.MoveNextAsync());
        using var cancel = new CancellationTokenSource();
        await using var other = TelegramBotPeer.ReadPagesAsync(manager, 456, cancel.Token).GetAsyncEnumerator();
        Assert.True(await other.MoveNextAsync());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await other.MoveNextAsync());
        Assert.Empty(factory.ListQueries);
    }
}
