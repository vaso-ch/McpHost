using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed class TelegramBotTests
{
    private static readonly string Token = "123:" + Guid.NewGuid().ToString("N");

    [Fact]
    public void Token_store_encrypts_replaces_and_removes_hermes_token()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "bot-test-" + Guid.NewGuid().ToString("N"));
        var store = new TelegramBotTokenStore(path, new FakeProtector());
        try
        {
            Assert.False(store.HasToken("hermes"));
            Assert.Throws<ArgumentException>(() => store.Save("other", Token));
            Assert.Throws<ArgumentException>(() => store.Save("hermes", "bad"));
            store.Save("hermes", Token);
            var bytes = File.ReadAllBytes(Path.Combine(path, "hermes.token.dpapi"));
            Assert.DoesNotContain(Token, Encoding.UTF8.GetString(bytes));
            Assert.Equal(Token, store.Load("hermes"));
            store.Clear("hermes");
            Assert.Null(store.Load("hermes"));
            Assert.Empty(Directory.GetFiles(path, "*.tmp"));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task Bot_module_uses_configured_token_and_returns_safe_identity()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "bot-test-" + Guid.NewGuid().ToString("N"));
        var store = new TelegramBotTokenStore(path, new FakeProtector());
        try
        {
            var factory = new FakeFactory();
            var manager = new TelegramBotManager(store, new TelegramApiGate(), factory);
            await using var module = new TelegramBotModule(manager, () => new AppConfiguration
            { TelegramBot = TelegramBotConfigurationTests.ValidBot() });
            await module.InitializeAsync(default);
            await module.StartAsync(default);
            Assert.Equal(ModuleState.NeedsAuth, module.GetStatus().State);
            var args = JsonSerializer.SerializeToElement(new { });
            var context = new ModuleExecutionContext("client", "correlation", DateTimeOffset.UtcNow.AddSeconds(5),
                default, 1, CallerRole.Client, [], new ExecutionLimits(50, 100, 1_048_576));
            Assert.Equal(ToolErrorCode.AUTH_REQUIRED,
                (await module.ExecuteAsync(TelegramBotModule.GetMeTool, args, context)).Error?.Code);
            store.Save("hermes", Token);
            Assert.Equal(ModuleState.Ready, module.GetStatus().State);
            var result = await module.ExecuteAsync(TelegramBotModule.GetMeTool, args, context);
            Assert.Null(result.Error);
            Assert.Equal(123L, result.Data!.Value.GetProperty("id").GetInt64());
            Assert.Equal("demo_bot", result.Data!.Value.GetProperty("username").GetString());
            Assert.Equal(1, factory.Calls);
            Assert.Equal(Token, factory.LastToken);
            var status = await module.ExecuteAsync(TelegramBotModule.GetStatusTool, args, context);
            Assert.True(status.Data!.Value.GetProperty("configured").GetBoolean());
            Assert.DoesNotContain(Token, status.Data.Value.GetRawText());
            Assert.DoesNotContain(Token, JsonSerializer.Serialize(module.GetStatus()));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task Selected_token_slot_controls_identity_and_keeps_update_offsets_separate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "bot-test-" + Guid.NewGuid().ToString("N"));
        var store = new TelegramBotTokenStore(path, new FakeProtector());
        try
        {
            var slot = "hermes";
            var factory = new FakeFactory();
            var manager = new TelegramBotManager(store, new TelegramApiGate(), factory, () => slot);
            store.Save("hermes", Token);
            Assert.True(manager.Configured);
            Assert.True((await manager.GetUpdatesAsync()).IsSuccess);
            Assert.True(await manager.AcknowledgeThroughAsync(10));
            slot = "grok";
            Assert.False(manager.Configured);
            store.Save("grok", "456:" + Guid.NewGuid().ToString("N"));
            Assert.True(manager.Configured);
            Assert.True((await manager.GetMeAsync()).IsSuccess);
            Assert.True(store.Load("grok") == factory.LastToken);
            Assert.True((await manager.GetUpdatesAsync()).IsSuccess);
            Assert.Equal(1, factory.LastOffset);
            slot = "hermes";
            Assert.True((await manager.GetUpdatesAsync()).IsSuccess);
            Assert.Equal(11, factory.LastOffset);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task Bot_updates_keep_offset_until_durable_consumer_acknowledges()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "bot-test-" + Guid.NewGuid().ToString("N"));
        var store = new TelegramBotTokenStore(path, new FakeProtector());
        try
        {
            store.Save("hermes", Token);
            var factory = new FakeFactory();
            var manager = new TelegramBotManager(store, new TelegramApiGate(), factory);
            var first = await manager.GetUpdatesAsync();
            Assert.True(first.IsSuccess);
            Assert.Equal(2, first.Value!.Updates.Count);
            Assert.Equal(1, factory.LastOffset);
            var duplicateRead = await manager.GetUpdatesAsync(afterId: 10);
            Assert.True(duplicateRead.IsSuccess);
            Assert.Equal(1, factory.LastOffset); // Merely reading cannot confirm Bot API updates.
            Assert.True(await manager.AcknowledgeThroughAsync(10));
            var next = await manager.GetUpdatesAsync();
            Assert.True(next.IsSuccess);
            Assert.Equal(11, factory.LastOffset);
            Assert.Single(next.Value!.Updates);
            Assert.Equal(11, next.Value.Updates[0].UpdateId);
            Assert.Null(next.Value.Updates[0].Payload.SenderId); // Anonymous admin is not trusted sender.
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private sealed class FakeFactory : ITelegramBotConnectionFactory
    {
        public int Calls { get; private set; }
        public string? LastToken { get; private set; }
        public int LastOffset { get; set; }
        public ITelegramBotConnection Create(string token)
        {
            Calls++;
            LastToken = token;
            return new FakeConnection(this);
        }
    }
    private sealed class FakeConnection(FakeFactory factory) : ITelegramBotConnection
    {
        public Task<TelegramBotIdentity> GetMeAsync(CancellationToken cancellationToken)
            => Task.FromResult(new TelegramBotIdentity(123, "demo_bot", "Demo"));
        public Task<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>> GetUpdatesAsync(int offset, int limit,
            CancellationToken cancellationToken)
        {
            factory.LastOffset = offset;
            IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>> updates =
            [
                new(10, new(100, 200, 1, "hello")),
                new(11, new(100, null, 2, "anonymous"))
            ];
            return Task.FromResult<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>>(
                updates.Where(item => item.UpdateId >= offset).Take(limit).ToArray());
        }
    }
    private sealed class FakeProtector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => [0x42, .. data.Reverse()];
        public byte[] Unprotect(byte[] data)
        {
            if (data.Length < 2 || data[0] != 0x42) throw new CryptographicException();
            return data[1..].Reverse().ToArray();
        }
    }
}
