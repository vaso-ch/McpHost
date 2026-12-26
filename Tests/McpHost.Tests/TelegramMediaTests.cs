using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using TL;
using Xunit;

namespace McpHost.Tests;

public sealed partial class TelegramTests
{
    [Fact]
    public async Task Download_media_stores_photo_and_document_and_reuses_or_overwrites_target()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
                storageSettings: settings), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        const string photo = """{"peer_type":"user","peer_id":11,"message_id":101}""";
        const string document = """{"peer_type":"user","peer_id":11,"message_id":102}""";
        var first = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool, photo, caller)).Data!.Value;
        Assert.Equal("downloaded", first.GetProperty("status").GetString());
        Assert.Equal("photo", first.GetProperty("kind").GetString());
        Assert.Equal(factory.DownloadBytes, File.ReadAllBytes(first.GetProperty("path").GetString()!));
        Assert.EndsWith("user-11-101.jpg", first.GetProperty("path").GetString());
        Assert.Equal(64, first.GetProperty("sha256").GetString()!.Length);
        Assert.Equal(1, factory.DownloadCalls);
        var second = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool, photo, caller)).Data!.Value;
        Assert.Equal("already_present", second.GetProperty("status").GetString());
        Assert.Equal(first.GetProperty("sha256").GetString(), second.GetProperty("sha256").GetString());
        Assert.Equal(1, factory.DownloadCalls);
        factory.DownloadBytes = "replacement"u8.ToArray();
        var overwrite = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool,
            """{"peer_type":"user","peer_id":11,"message_id":101,"overwrite":true}""", caller)).Data!.Value;
        Assert.Equal("downloaded", overwrite.GetProperty("status").GetString());
        Assert.Equal(factory.DownloadBytes, File.ReadAllBytes(overwrite.GetProperty("path").GetString()!));
        Assert.Equal(2, factory.DownloadCalls);
        var doc = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool, document, caller)).Data!.Value;
        Assert.Equal("safe.txt", doc.GetProperty("file_name").GetString());
        Assert.EndsWith("user-11-102.txt", doc.GetProperty("path").GetString());
        var thumb = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool,
            """{"peer_type":"user","peer_id":11,"message_id":101,"variant":"thumb"}""", caller)).Data!.Value;
        Assert.EndsWith("user-11-101-thumb.jpg", thumb.GetProperty("path").GetString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(doc.GetProperty("path").GetString()!)!, "*.tmp"));
    }

    [Fact]
    public async Task Download_media_rejects_policy_and_bad_media_without_writing_files()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
                storageSettings: settings), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        const string tool = TelegramUserModule.DownloadMediaTool;
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":999,"message_id":101}""", caller)).Error!.Code);
        Assert.Equal(0, factory.DownloadCalls);
        Assert.Equal(ToolErrorCode.NOT_FOUND, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":100}""", caller)).Error!.Code);
        Assert.Equal(ToolErrorCode.NOT_FOUND, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":999}""", caller)).Error!.Code);
        factory.MessageFailure = new TelegramMessageNotFoundException();
        Assert.Equal(ToolErrorCode.NOT_FOUND, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":102}""", caller)).Error!.Code);
        factory.MessageFailure = null;
        Assert.NotNull((await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":101,"variant":"bad"}""", caller)).ProtocolError);
        Assert.NotNull((await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":101,"path":"C:\\unexpected"}""", caller)).ProtocolError);
        var noScope = SettingsService.GenerateKey(KeyRole.Client, "no-telegram-scope", []);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [.. settings.Desired.Keys, noScope] }).Success);
        var noScopeCaller = registry.Authenticate(noScope.Secret.Reveal())!;
        var noScopeCalls = factory.DownloadCalls;
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":101}""", noScopeCaller)).Error!.Code);
        Assert.Equal(noScopeCalls, factory.DownloadCalls);
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with
            { TelegramReadAllowlist = [] } }).Success);
        var calls = factory.DownloadCalls;
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(tool,
            """{"peer_type":"user","peer_id":11,"message_id":101}""", caller)).Error!.Code);
        Assert.Equal(calls, factory.DownloadCalls);
    }

    [Fact]
    public async Task Download_media_limits_and_failures_remove_partial_files()
    {
        var settings = ModuleSettings(true, out var secret);
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with
            { TelegramMedia = new() { MaxDownloadBytes = 8 } } }).Success);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
                storageSettings: settings), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        const string args = """{"peer_type":"user","peer_id":11,"message_id":102}""";
        const string tool = TelegramUserModule.DownloadMediaTool;
        var folder = Path.Combine(ToolStorageService.ResolveRoot(settings), tool, "temporary", "telegram-test-client");
        factory.DownloadDeclaredSize = 12;
        Assert.Equal(ToolErrorCode.RESPONSE_TOO_LARGE, (await registry.ExecuteAsync(tool, args, caller)).Error!.Code);
        factory.DownloadDeclaredSize = 1;
        Assert.Equal(ToolErrorCode.RESPONSE_TOO_LARGE, (await registry.ExecuteAsync(tool, args, caller)).Error!.Code);
        factory.DownloadPartialFailure = new TimeoutException("synthetic timeout");
        Assert.Equal(ToolErrorCode.TIMEOUT, (await registry.ExecuteAsync(tool, args, caller)).Error!.Code);
        factory.DownloadPartialFailure = null;
        factory.DownloadFailure = new RpcException(420, "FLOOD_WAIT_17", 17);
        Assert.Equal(ToolErrorCode.RATE_LIMITED, (await registry.ExecuteAsync(tool, args, caller)).Error!.Code);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task Download_stream_enforces_actual_size_and_cancellation()
    {
        await using var target = new MemoryStream();
        using var limited = new TelegramLimitedStream(target, 4, CancellationToken.None);
        await limited.WriteAsync("123"u8.ToArray());
        await Assert.ThrowsAsync<TelegramMediaTooLargeException>(async () =>
            await limited.WriteAsync("45"u8.ToArray()));
        Assert.Equal("123"u8.ToArray(), target.ToArray());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var stopped = new TelegramLimitedStream(target, 4, cancelled.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await stopped.WriteAsync("4"u8.ToArray()));
    }

    [Fact]
    public async Task Download_media_ignores_untrusted_filename_for_destination()
    {
        var settings = ModuleSettings(true, out var secret);
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, () => settings.Current.Configuration.TelegramReadAllowlist,
                storageSettings: settings), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(secret)!;
        foreach (var sourceName in new[] { "..\\CON.exe", "C:\\x", "CON", "folder/name.txt" })
        {
            factory.MessagesOverride =
                [new(102, "2026-09-25T12:00:00Z", "", new("document", sourceName, "text/plain", 2))];
            var result = (await registry.ExecuteAsync(TelegramUserModule.DownloadMediaTool,
                """{"peer_type":"user","peer_id":11,"message_id":102,"overwrite":true}""", caller)).Data!.Value;
            var path = result.GetProperty("path").GetString()!;
            Assert.Equal(Path.Combine(ToolStorageService.ResolveRoot(settings),
                "telegram_user_download_media", "temporary", "telegram-test-client", "user-11-102.txt"), path);
            Assert.DoesNotContain('\\', result.GetProperty("file_name").GetString()!);
            Assert.DoesNotContain('/', result.GetProperty("file_name").GetString()!);
        }
    }

    [Fact]
    public async Task Download_media_removes_expired_files_at_module_start()
    {
        var settings = ModuleSettings(true, out _);
        var folder = Path.Combine(ToolStorageService.ResolveRoot(settings),
            TelegramUserModule.DownloadMediaTool, "temporary", "telegram-test-client");
        Directory.CreateDirectory(folder);
        var oldFile = Path.Combine(folder, "old.bin");
        var freshFile = Path.Combine(folder, "fresh.bin");
        File.WriteAllBytes(oldFile, [1]);
        File.WriteAllBytes(freshFile, [2]);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-8));
        var factory = new FakeFactory();
        await using var manager = new TelegramSessionManager(Store(), factory);
        await manager.ConfigureAsync(Settings());
        await manager.LoginAsync(new FakePrompt());
        await using var registry = new ModuleRegistry(settings,
            [new(new TelegramUserModule(manager, storageSettings: settings), flags => flags.TelegramUser)]);
        await registry.InitializeAsync();
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(freshFile));
    }

    [Fact]
    public void Protected_or_expiring_telegram_media_is_not_downloadable()
    {
        var ordinary = new Message
        {
            media = new MessageMediaPhoto { photo = new Photo(), ttl_seconds = 0 }
        };
        Assert.True(WTelegramConnectionFactory.DownloadAllowed(ordinary));
        Assert.False(WTelegramConnectionFactory.DownloadAllowed(new Message
        {
            flags = Message.Flags.noforwards,
            media = new MessageMediaPhoto { photo = new Photo(), ttl_seconds = 0 }
        }));
        Assert.False(WTelegramConnectionFactory.DownloadAllowed(new Message
        {
            media = new MessageMediaPhoto { photo = new Photo(), ttl_seconds = 5 }
        }));
        Assert.False(WTelegramConnectionFactory.DownloadAllowed(new Message
        {
            media = new MessageMediaToDo()
        }));
    }
}
