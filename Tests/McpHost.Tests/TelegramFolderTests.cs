using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed class TelegramFolderTests
{
    [Fact]
    public void Explicit_peers_are_included_even_when_read_or_archived_and_exclusions_take_priority()
    {
        var person = new TelegramPeer("user", 42);
        var blocked = new TelegramPeer("user", 43);
        var rules = new TelegramFolderRules(new HashSet<TelegramPeer> { person, blocked },
            new HashSet<TelegramPeer> { blocked }, false, false, false, false, false,
            true, true, true);
        Assert.False(rules.HasDynamicTypes);
        Assert.True(rules.Includes(new(person, true, false, false, false, true, true, true)));
        Assert.False(rules.Includes(new(blocked, true, false, false, false, false, false, false)));
    }

    [Fact]
    public void Type_based_folder_rules_keep_eligible_dialogs_and_apply_exclusions()
    {
        var rules = new TelegramFolderRules(new HashSet<TelegramPeer>(), new HashSet<TelegramPeer>(),
            true, false, true, false, false, true, true, true);
        Assert.True(rules.HasDynamicTypes);
        Assert.True(rules.Includes(new(new("user", 1), true, false, false, false, false, false, false)));
        Assert.True(rules.Includes(new(new("channel", 2), false, false, true, false, false, false, false)));
        Assert.False(rules.Includes(new(new("user", 3), false, false, false, false, false, false, false)));
        Assert.False(rules.Includes(new(new("user", 4), true, false, false, false, true, false, false)));
        Assert.False(rules.Includes(new(new("user", 5), true, false, false, false, false, true, false)));
        Assert.False(rules.Includes(new(new("user", 6), true, false, false, false, false, false, true)));
    }
}
