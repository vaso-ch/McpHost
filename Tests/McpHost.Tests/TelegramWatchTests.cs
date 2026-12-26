using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpHost.Tests;

public sealed partial class TelegramTests
{
    private const string WatchTool = TelegramUserModule.WatchChatTool;
    private const string ListTool = TelegramUserModule.ListWatchesTool;
    private const string StopTool = TelegramUserModule.UnwatchChatTool;
    private const string DeliveryToken = "independent-test-delivery-secret-123456";
    private static readonly TelegramPeer Family = new("chat", 22);
    private static readonly TelegramPeer Events = new("channel", 33);

    private sealed class Delivery : IWatchDelivery
    {
        public readonly List<TelegramWatchEvent> Calls = [];
        public Func<TelegramWatchEvent, WatchDeliveryResult> Respond = _ => new();
        public Func<TelegramWatchEvent, Task<WatchDeliveryResult>>? RespondAsync;
        public Task<WatchDeliveryResult> SendAsync(TelegramWatchReceiver receiver, SecretValue secret,
            TelegramWatchEvent data, CancellationToken token)
        {
            Calls.Add(data);
            return RespondAsync?.Invoke(data) ?? Task.FromResult(Respond(data));
        }
    }

    private sealed class WatchFixture : IAsyncDisposable
    {
        internal readonly ManualClock Clock = new();
        internal readonly FakeFactory Telegram = new();
        internal readonly Delivery Receiver = new();
        internal readonly ApiKey First = Key("grok-1"), Second = Key("grok-2");
        internal readonly TelegramSessionManager Session;
        internal readonly SettingsService Config;
        internal readonly TelegramWatchStore Store;
        internal readonly TestProtector Protector;
        internal TelegramWatchService Service;
        private static ApiKey Key(string client) => SettingsService.GenerateKey(KeyRole.Client, client,
            [new("telegram_user", Operation.Read)]);

        public WatchFixture(TelegramTests owner)
        {
            Protector = owner._protector;
            Config = new(new SettingsStore(Path.Combine(owner._path, "config"), Protector), Clock);
            var pin = new string('A', 64);
            Assert.True(Config.SaveAndApply(new AppSettings
            {
                Keys = [First, Second],
                Configuration = new()
                {
                    Modules = new() { TelegramUser = true },
                    TelegramReadAllowlist = [new("chat", 22), new("channel", 33)],
                    TelegramDialogCatalogClients = [First.ClientId],
                    TelegramWatchReceivers =
                    [
                        TelegramWatchReceiver.Create(First.ClientId, "agent-a", 21001, pin, DeliveryToken, Protector),
                        TelegramWatchReceiver.Create(Second.ClientId, "agent-b", 21002, pin, DeliveryToken + "2", Protector)
                    ]
                }
            }).Success);
            Assert.True(Config.Reload().Success);
            Session = new(owner.Store(), Telegram, Clock);
            Store = new(Config.StorageDirectory!);
            Service = NewService();
        }

        internal TelegramWatchService NewService() => new(Config, Session, Clock, Receiver, Protector);
        internal async Task Connect()
        {
            await Session.ConfigureAsync(Settings());
            await Session.LoginAsync(new FakePrompt());
            Assert.Equal(123L, Session.ConnectedAccountId);
        }

        internal void History(int high, int count) => Telegram.MessagesOverride =
            Enumerable.Range(high - count + 1, count).Reverse().Select(id =>
                new TelegramMessageSummary(id, "2026-10-13T00:00:00Z", Marker, null)).ToArray();

        internal void Save(AppConfiguration config) =>
            Assert.True(Config.SaveAndApply(Config.Desired with { Configuration = config }).Success);

        internal Task<ModuleResult> Call(WatchCommand command, ApiKey? key = null)
        {
            key ??= First;
            return Service.ExecuteAsync(command, new(key.ClientId, "test", Clock.GetUtcNow().AddMinutes(1),
                default, 1, CallerRole.Client, [new("telegram_user", ToolAccess.Read)], new(50, 100, 1048576), KeyId: key.KeyId));
        }

        internal Task<ModuleResult> Watch(TelegramPeer peer, int? seconds = null, ApiKey? key = null, Guid? request = null) =>
            Call(new(peer, request ?? Guid.NewGuid(), seconds, null, null, null), key);
        internal Task<ModuleResult> Stop(Guid id, ApiKey? key = null) => Call(new(null, default, null, id, null, null), key);
        internal Task<ModuleResult> List(ApiKey? key = null, int? limit = null, Guid? cursor = null) =>
            Call(new(null, default, null, null, limit, cursor), key);
        internal ChatWatch[] Rows => Store.Update(rows => rows.ToArray());
        internal Task DeliverAsync() => Task.WhenAll(Service.ScheduleDeliveries());

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            await Session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Watch_event_with_media_does_not_download_or_include_media()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(0, 0);
        await f.Watch(Family);
        f.Telegram.MessagesOverride =
            [new(1, "2026-10-13T00:00:00Z", "", new("photo", "private-image.jpg", "image/jpeg", 2))];
        await f.Service.PollAsync();
        await f.DeliverAsync();
        Assert.Equal(0, f.Telegram.DownloadCalls);
        var data = Assert.Single(f.Receiver.Calls);
        var json = JsonSerializer.Serialize(data, TelegramWatchEvent.Json);
        Assert.DoesNotContain("private-image.jpg", json);
        Assert.DoesNotContain("media", json, StringComparison.OrdinalIgnoreCase);
    }

    private static Guid WatchId(ModuleResult receipt) => receipt.Data!.Value.GetProperty("watch_id").GetGuid();

    [Fact]
    public async Task Keys_with_the_same_client_and_agent_cannot_list_stop_or_resume_each_others_watches()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(3, 1);
        var other = SettingsService.GenerateKey(KeyRole.Client, f.First.ClientId, f.First.Scopes);
        Assert.True(f.Config.SaveAndApply(f.Config.Current with { Keys = f.Config.Current.Keys.Add(other) }).Success);
        var request = Guid.NewGuid();
        var first = WatchId(await f.Watch(Family, request: request));
        var second = WatchId(await f.Watch(Family, key: other, request: request));
        Assert.NotEqual(first, second);
        Assert.Equal(ToolErrorCode.NOT_FOUND, (await f.Stop(first, other)).Error!.Code);
        Assert.Equal(second, Assert.Single((await f.List(other)).Data!.Value.GetProperty("watches").EnumerateArray())
            .GetProperty("watch_id").GetGuid());
        await f.Watch(Events);
        var cursor = (await f.List(limit: 1)).Data!.Value.GetProperty("next_cursor").GetGuid();
        Assert.NotNull((await f.List(other, 1, cursor)).ProtocolError);
        var editor = new SettingsEditor(f.Config);
        Assert.True(editor.SetTelegramCatalog(other.KeyId, false));
        Assert.True(editor.Save().Success);
        var module = new TelegramUserModule(f.Session, manageConnection: false,
            catalogClients: () => f.Config.Current.Configuration.TelegramDialogCatalogClients,
            catalogKeys: () => f.Config.Current.Configuration.TelegramDialogCatalogKeyIds);
        await using var registry = new ModuleRegistry(f.Config, [new(module, m => m.TelegramUser)]);
        await registry.InitializeAsync();
        var denied = registry.Authenticate(other.Secret.Reveal());
        var allowed = registry.Authenticate(f.First.Secret.Reveal());
        Assert.Contains(registry.ListTools(allowed), t => t.Name == TelegramUserModule.ListAllDialogsTool);
        Assert.DoesNotContain(registry.ListTools(denied), t => t.Name == TelegramUserModule.ListAllDialogsTool);
        var result = await registry.ExecuteAsync(TelegramUserModule.ListAllDialogsTool, "{}", denied);
        Assert.Equal(ToolErrorCode.FORBIDDEN, result.Error!.Code);
    }

    [Fact]
    public async Task Watch_tools_bind_the_authenticated_key_validate_requests_and_do_not_require_write()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        var module = new TelegramUserModule(f.Session, manageConnection: false, watches: f.Service);
        await using var registry = new ModuleRegistry(f.Config, [new(module, m => m.TelegramUser)]);
        await registry.InitializeAsync();
        var caller = registry.Authenticate(f.First.Secret.Reveal())!;
        var tools = registry.ListTools(caller).Where(t => t.Name is WatchTool or ListTool or StopTool).ToArray();
        Assert.Equal(3, tools.Length);
        Assert.All(tools, t => Assert.Equal(ToolAccess.Read, t.Access));
        var request = Guid.NewGuid();
        string Input(string fields) => $$"""{"peer_type":"chat","peer_id":22,"request_id":"{{request}}",{{fields}}}""";
        foreach (var invalid in new[] { "\"duration_seconds\":0", "\"duration_seconds\":31536001",
            "\"permanent\":false", "\"permanent\":true,\"duration_seconds\":1", "\"permanent\":true,\"url\":\"http://example.com\"",
            "\"permanent\":true,\"client_id\":\"grok-2\"", "\"duration_seconds\":1.5", "\"permanent\":true,\"permanent\":true" })
            Assert.NotNull((await registry.ExecuteAsync(WatchTool, Input(invalid), caller)).ProtocolError);
        var args = Input("\"permanent\":true");
        var result = await registry.ExecuteAsync(WatchTool, args, caller);
        Assert.False(result.IsError);
        Assert.Equal(f.First.KeyId, Assert.Single(f.Rows).KeyId);
        var id = result.Data!.Value.GetProperty("watch_id").GetGuid();
        Assert.Equal(JsonValueKind.Null, result.Data.Value.GetProperty("expires_at").ValueKind);
        Assert.Single((await registry.ExecuteAsync(ListTool, "{}", caller)).Data!.Value.GetProperty("watches").EnumerateArray());
        var stopped = await registry.ExecuteAsync(StopTool, JsonSerializer.Serialize(new { watch_id = id }), caller);
        Assert.Equal("stopped", stopped.Data!.Value.GetProperty("status").GetString());
        Assert.All(f.Telegram.HistoryQueries, q => Assert.False(q.MarkRead));
        Assert.Empty(f.Telegram.SendQueries);
    }

    [Fact]
    public async Task Watches_support_a_permanent_group_and_a_three_hour_channel_with_independent_lifetimes()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(10, 2);
        var one = WatchId(await f.Watch(Family));
        var request = Guid.NewGuid();
        var temporary = await f.Watch(Events, 10800, request: request);
        var two = WatchId(temporary);
        Assert.NotEqual(one, two);
        Assert.Equal(f.Clock.GetUtcNow().AddHours(3), temporary.Data!.Value.GetProperty("expires_at").GetDateTimeOffset());
        f.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(temporary.Data.Value.GetRawText(), (await f.Watch(Events, 10800, request: request)).Data!.Value.GetRawText());
        Assert.NotNull((await f.Watch(Family, 10800, request: request)).ProtocolError);
        Assert.NotNull((await f.Watch(Events, 7200, request: request)).ProtocolError);
        f.History(11, 3);
        await f.Service.PollAsync();
        Assert.All(f.Rows, w => Assert.Equal(11, Assert.Single(w.Queue).MessageId));
        Assert.Equal(two, WatchId(await f.Watch(Events, 3600)));
        Assert.Equal(11, Assert.Single(f.Rows.Single(w => w.WatchId == two).Queue).MessageId);
        var page = (await f.List(limit: 1)).Data!.Value;
        var cursor = page.GetProperty("next_cursor").GetGuid();
        Assert.NotNull((await f.List(f.Second, 1, cursor)).ProtocolError);
        Assert.Equal(two, (await f.List(limit: 1, cursor: cursor)).Data!.Value.GetProperty("watches")[0].GetProperty("watch_id").GetGuid());
        Assert.Empty((await f.List(f.Second)).Data!.Value.GetProperty("watches").EnumerateArray());
        Assert.Equal(ToolErrorCode.NOT_FOUND, (await f.Stop(one, f.Second)).Error!.Code);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await f.DeliverAsync();
        Assert.Equal(one, Assert.Single(f.Receiver.Calls).WatchId);
        Assert.Equal("expired", f.Rows.Single(w => w.WatchId == two).State);
        Assert.Empty(f.Rows.Single(w => w.WatchId == two).Queue);
        Assert.NotEqual(two, WatchId(await f.Watch(Events, 10800)));
        Assert.Equal("stopped", (await f.Stop(one)).Data!.Value.GetProperty("status").GetString());
        Assert.Equal("already_stopped", (await f.Stop(one)).Data!.Value.GetProperty("status").GetString());
        Assert.Single(f.Rows, w => w.Live);
    }

    [Fact]
    public async Task Watch_slow_receiver_does_not_delay_later_events_for_another_client()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(0, 0);
        var slow = WatchId(await f.Watch(Family));
        var fast = WatchId(await f.Watch(Events, key: f.Second));
        var pending = new TaskCompletionSource<WatchDeliveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Receiver.RespondAsync = e => e.WatchId == slow ? pending.Task : Task.FromResult(new WatchDeliveryResult());
        f.History(1, 1);
        await f.Service.PollAsync();
        var first = f.DeliverAsync();
        try
        {
            Assert.False(first.IsCompleted);
            f.History(2, 2);
            await f.Service.PollAsync();
            await f.DeliverAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(f.Receiver.Calls, c => c.WatchId == slow);
            Assert.Equal(new[] { 1, 2 }, f.Receiver.Calls.Where(c => c.WatchId == fast).Select(c => c.MessageId));
        }
        finally { pending.TrySetResult(new()); await first; }
        Assert.Equal(new[] { 1, 2 }, f.Receiver.Calls.Where(c => c.WatchId == slow).Select(c => c.MessageId));
        Assert.All(f.Rows, w => Assert.Empty(w.Queue));
    }

    [Fact]
    public async Task Watch_poll_shares_pages_without_gaps_retries_lost_ack_and_resumes_after_restart()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(10, 2);
        var a = WatchId(await f.Watch(Family));
        var b = WatchId(await f.Watch(Family, key: f.Second));
        f.History(218, 210);
        f.Telegram.HistoryQueries.Clear();
        f.Telegram.ExpireHistoryCursors = true;
        await f.Service.PollAsync();
        Assert.All(f.Rows, w => { Assert.Equal(10, w.Position); Assert.Empty(w.Queue); });
        f.Telegram.ExpireHistoryCursors = false;
        f.Telegram.HistoryQueries.Clear();
        await f.Service.PollAsync();
        Assert.Equal(3, f.Telegram.HistoryQueries.Count);
        Assert.All(f.Telegram.HistoryQueries, q => Assert.False(q.MarkRead));
        Assert.All(f.Rows, w => Assert.Equal(Enumerable.Range(11, 208), w.Queue.Select(e => e.MessageId)));
        await f.Service.PollAsync();
        Assert.All(f.Rows, w => Assert.Equal(208, w.Queue.Count));
        var disk = File.ReadAllText(Path.Combine(f.Config.StorageDirectory!, "telegram-watches", "subscriptions.json"));
        Assert.DoesNotContain(Marker, disk);
        Assert.DoesNotContain(f.First.Secret.Reveal(), disk);
        Assert.DoesNotContain(DeliveryToken, disk + File.ReadAllText(Path.Combine(f.Config.StorageDirectory!, "settings.json")));
        f.Receiver.Respond = e => e.WatchId == a ? new("TIMEOUT") : new("HTTP_429", RetryAfter: TimeSpan.FromSeconds(40));
        await f.DeliverAsync();
        var first = f.Receiver.Calls.Single(e => e.WatchId == a);
        Assert.Equal(11, first.MessageId);
        Assert.Equal(2, f.Receiver.Calls.Count);
        await f.Service.DisposeAsync();
        f.Service = f.NewService();
        f.History(220, 4);
        await f.Service.PollAsync();
        Assert.All(f.Rows, w => Assert.Equal(210, w.Queue.Count));
        f.Clock.Advance(TimeSpan.FromSeconds(4));
        await f.DeliverAsync();
        Assert.Equal(2, f.Receiver.Calls.Count);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Receiver.Respond = e => e.MessageId == 11 ? new() : new("HTTP_403", true);
        await f.DeliverAsync();
        Assert.Equal(first.EventId, f.Receiver.Calls[2].EventId);
        Assert.Equal(12, f.Receiver.Calls[3].MessageId);
        Assert.Equal("paused", f.Rows.Single(w => w.WatchId == a).State);
        Assert.Single(f.Receiver.Calls, e => e.WatchId == b);
        f.Clock.Advance(TimeSpan.FromSeconds(35));
        await f.DeliverAsync();
        Assert.Equal(2, f.Receiver.Calls.Count(e => e.WatchId == a && e.MessageId == 11));
        Assert.Equal(2, f.Receiver.Calls.Count(e => e.WatchId == b && e.MessageId == 11));
        Assert.All(f.Rows, w => Assert.NotNull(w.LastDeliveredAt));
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("revoked")]
    [InlineData("scope")]
    [InlineData("receiver")]
    [InlineData("account")]
    [InlineData("expires")]
    [InlineData("tray")]
    public async Task Watch_revocation_and_tray_stop_discard_pending_events(string cause)
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(0, 0);
        var id = WatchId(await f.Watch(Family));
        Assert.Equal(0, Assert.Single(f.Rows).Position);
        f.History(1, 1);
        await f.Service.PollAsync();
        var view = Assert.Single(f.Store.ListForTray());
        Assert.Equal(1, view.PendingCount);
        var config = f.Config.Current.Configuration;
        switch (cause)
        {
            case "peer": f.Save(config with { TelegramReadAllowlist = [] }); break;
            case "revoked": Assert.True(f.Config.Revoke(f.First.KeyId).Success); break;
            case "scope":
                Assert.True(f.Config.SaveAndApply(f.Config.Current with { Keys = [f.First with { Scopes = [] }, f.Second] }).Success);
                break;
            case "receiver":
                f.Save(config with { TelegramWatchReceivers = [config.TelegramWatchReceivers[0] with { AgentId = "new-agent" }] });
                break;
            case "account": f.Telegram.AccountId = 456; break;
            case "expires":
                Assert.True(f.Config.SaveAndApply(f.Config.Current with
                    { Keys = [f.First with { ExpiresAt = f.Clock.GetUtcNow().AddSeconds(1) }, f.Second] }).Success);
                f.Clock.Advance(TimeSpan.FromSeconds(1));
                break;
            case "tray": f.Store.StopFromTray(id); break;
        }
        await f.DeliverAsync();
        Assert.Empty(f.Receiver.Calls);
        Assert.Empty(f.Store.ListForTray());
        var stopped = Assert.Single(f.Rows);
        Assert.Equal("stopped", stopped.State);
        Assert.Empty(stopped.Queue);
        if (cause == "account") Assert.Empty((await f.List()).Data!.Value.GetProperty("watches").EnumerateArray());
    }

    [Fact]
    public async Task Watch_catalog_permission_is_insufficient_and_failed_initial_read_does_not_subscribe()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        var rejected = await f.Watch(new("user", 11));
        Assert.Equal(ToolErrorCode.FORBIDDEN, rejected.Error!.Code);
        Assert.Equal("policy", rejected.Error.Reason);
        var cfg = f.Config.Current.Configuration;
        f.Save(cfg with { TelegramWatchReceivers = [] });
        Assert.Equal(ToolErrorCode.MODULE_UNAVAILABLE, (await f.Watch(Family)).Error!.Code);
        Assert.Empty(f.Telegram.HistoryQueries);
        var bad = TelegramWatchReceiver.Create(f.First.ClientId, "agent", 21001, new string('A', 64),
            f.First.Secret.Reveal(), f.Protector);
        Assert.False(f.Config.SaveAndApply(f.Config.Current with { Configuration = cfg with { TelegramWatchReceivers = [bad] } }).Success);
        f.Save(cfg);
        f.Telegram.HistoryFailure = new TL.RpcException(420, "FLOOD_WAIT_17");
        var failed = await f.Watch(Family);
        Assert.Equal(ToolErrorCode.RATE_LIMITED, failed.Error!.Code);
        Assert.Equal(17, failed.Error.RetryAfterSeconds);
        Assert.Empty(f.Rows);
    }

    [Fact]
    public async Task Watch_pause_backoff_and_recovery_preserve_position_and_do_not_mark_read()
    {
        await using var f = new WatchFixture(this);
        await f.Connect();
        f.History(2, 2);
        await f.Watch(Family);
        var config = f.Config.Current.Configuration;
        f.Save(config with { Modules = new() });
        f.History(4, 4);
        await f.Service.PollAsync();
        Assert.Equal("paused", f.Rows.Single().State);
        Assert.Single(f.Telegram.HistoryQueries);
        f.Save(config);
        f.Telegram.HistoryFailure = new TL.RpcException(420, "FLOOD_WAIT_17");
        await f.Service.PollAsync();
        f.Telegram.HistoryFailure = null;
        f.Clock.Advance(TimeSpan.FromSeconds(16));
        await f.Service.PollAsync();
        Assert.Equal(2, f.Telegram.HistoryQueries.Count);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.Service.PollAsync();
        Assert.Equal(new[] { 3, 4 }, f.Rows.Single().Queue.Select(e => e.MessageId));
        await f.Session.SuspendAsync();
        await f.DeliverAsync();
        Assert.Empty(f.Receiver.Calls);
        await f.Session.ResumeAsync();
        await f.DeliverAsync();
        Assert.Equal(new[] { 3, 4 }, f.Receiver.Calls.Select(e => e.MessageId));
        Assert.All(f.Telegram.HistoryQueries, q => Assert.False(q.MarkRead));
    }

    [DpapiFact]
    public async Task Watch_adapter_pins_https_authenticates_and_deduplicates_after_restart()
    {
        using var cert = TelegramAdapterInbox.Certificate(_path, "client", "agent", true, _protector);
        using var restored = TelegramAdapterInbox.Certificate(_path, "client", "agent", false, _protector);
        var pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        Assert.Equal(pin, restored.GetCertHashString(HashAlgorithmName.SHA256));
        var secret = SecretValue.FromValue(DeliveryToken);
        var data = new TelegramWatchEvent(1, "telegram_user.new_message", Guid.NewGuid(), Guid.NewGuid(), "agent",
            "channel", 33, 42, DateTimeOffset.UtcNow);
        var transport = new TelegramWatchDelivery();
        using (var inbox = new TelegramAdapterInbox(_path, "client", "agent"))
        {
            await using var server = TelegramLocalAdapter.Build(0, restored, inbox, () => secret);
            await server.StartAsync();
            var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            Assert.StartsWith("https://127.0.0.1:", address);
            var target = TelegramWatchReceiver.Create("client", "agent", new Uri(address).Port, pin, DeliveryToken, _protector);
            Assert.Equal("CERTIFICATE", (await transport.SendAsync(target with { CertificateSha256 = new string('0', 64) },
                secret, data, default)).Error);
            Assert.Equal("HTTP_401", (await transport.SendAsync(target, SecretValue.Generate(), data, default)).Error);
            Assert.Equal("HTTP_400", (await transport.SendAsync(target, secret, data with { AgentId = "wrong" }, default)).Error);
            Assert.Null((await transport.SendAsync(target, secret, data, default)).Error);
            Assert.Null((await transport.SendAsync(target, secret, data, default)).Error);
            await server.StopAsync();
        }
        using (var inbox = new TelegramAdapterInbox(_path, "client", "agent"))
        {
            Assert.True(inbox.Accept(data, data.EventId.ToString()));
            var output = new StringWriter();
            using var stop = new CancellationTokenSource();
            var ack = JsonSerializer.Serialize(new TelegramWatchAck(data.EventId, true), TelegramWatchEvent.Json);
            await inbox.ForwardAsync(new StringReader(ack), output, stop.Token);
            var line = Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(data, JsonSerializer.Deserialize<TelegramWatchEvent>(line, TelegramWatchEvent.Json));
            Assert.DoesNotContain(DeliveryToken, line);
        }
        using var final = new TelegramAdapterInbox(_path, "client", "agent");
        Assert.True(final.Accept(data, data.EventId.ToString()));
        using var timeout = new CancellationTokenSource(100);
        var duplicate = new StringWriter();
        await final.ForwardAsync(new StringReader(""), duplicate, timeout.Token);
        Assert.Empty(duplicate.ToString());
    }

    [DpapiFact]
    public async Task Watch_adapter_process_receives_real_https_and_forwards_only_metadata_over_stdio()
    {
        using var cert = TelegramAdapterInbox.Certificate(_path, "test-client", "test-agent", true);
        var pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var target = TelegramWatchReceiver.Create("test-client", "test-agent", port, pin, DeliveryToken);
        var config = new SettingsService(new SettingsStore(_path));
        var key = SettingsService.GenerateKey(KeyRole.Client, "test-client", [new("telegram_user", Operation.Read)]);
        Assert.True(config.SaveAndApply(new AppSettings
        {
            Keys = [key],
            Configuration = new()
            {
                Modules = new() { TelegramUser = true }, TelegramReadAllowlist = [new("chat", 22)],
                TelegramWatchReceivers = [target]
            }
        }).Success);
        Assert.DoesNotContain(DeliveryToken, File.ReadAllText(Path.Combine(_path, "settings.json")));
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "McpHost.dll"), "--telegram-adapter",
            "test-client", "test-agent", "--config-path", _path }) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var factory = new FakeFactory { MessagesOverride = [] };
            await using var session = new TelegramSessionManager(Store(), factory);
            await session.ConfigureAsync(Settings());
            await session.LoginAsync(new FakePrompt());
            var service = new TelegramWatchService(config, session);
            await using var registry = new ModuleRegistry(config, [new(new TelegramUserModule(session,
                manageConnection: false, watches: service), m => m.TelegramUser)]);
            await registry.InitializeAsync();
            var receipt = await registry.ExecuteAsync(WatchTool, JsonSerializer.Serialize(new
            {
                peer_type = "chat", peer_id = 22, request_id = Guid.NewGuid(), permanent = true
            }), registry.Authenticate(key.Secret.Reveal()));
            Assert.False(receipt.IsError);
            factory.MessagesOverride = [new(100, "2026-12-19T12:00:00Z", Marker, null)];
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            Assert.DoesNotContain(Marker, line);
            Assert.DoesNotContain(DeliveryToken, line);
            var data = JsonSerializer.Deserialize<TelegramWatchEvent>(line, TelegramWatchEvent.Json)!;
            Assert.Equal(100, data.MessageId);
            Assert.Equal(receipt.Data!.Value.GetProperty("watch_id").GetGuid(), data.WatchId);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new TelegramWatchAck(data.EventId, true),
                TelegramWatchEvent.Json));
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.DoesNotContain(DeliveryToken, await process.StandardError.ReadToEndAsync());
            var store = new TelegramWatchStore(_path);
            while (Assert.Single(store.ListForTray()).LastDeliveredAt is null) await Task.Delay(30, timeout.Token);
            Assert.Equal(0, Assert.Single(store.ListForTray()).PendingCount);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}
