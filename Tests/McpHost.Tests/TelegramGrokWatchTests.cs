using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed partial class TelegramTests
{
    private sealed class GrokHandler(params int[] results) : HttpMessageHandler
    {
        internal List<JsonElement> Bodies { get; } = [];
        internal List<Guid> Keys { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.Scheme != "https" || !request.Headers.Contains("X-Test"))
                throw new InvalidOperationException();
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
            int status;
            lock (Bodies)
            {
                Keys.Add(Guid.Parse(request.Headers.GetValues("Idempotency-Key").Single()));
                Bodies.Add(body);
                status = results.ElementAtOrDefault(Bodies.Count - 1);
            }
            if (status == -1) throw new TaskCanceledException();
            var response = new HttpResponseMessage((HttpStatusCode)(status == 0 ? 204 : status));
            if (status == 429) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(40));
            return response;
        }
    }

    private static async Task<AgentWebhookStore> ConfigureGrok(WatchFixture f, GrokHandler handler, bool text = false)
    {
        await f.Connect();
        f.History(1, 1);
        var endpoints = new AgentWebhookStore(f.Config.StorageDirectory!, f.Protector);
        endpoints.Save("agent-a", "https://example.invalid/one", "X-Test", "synthetic-value");
        f.Save(f.Config.Current.Configuration with
        {
            TelegramWatchReceivers = [new(f.First.ClientId, "agent-a") { IncludeText = text },
                f.Config.Current.Configuration.TelegramWatchReceivers[1]],
            TelegramWatchCircles = new() { CloseUserIds = [41], MiddleUserIds = [42] }
        });
        Assert.True(f.Config.Reload().Success);
        await f.Service.DisposeAsync();
        f.Service = new(f.Config, f.Session, f.Clock, f.Receiver, f.Protector, handler);
        return endpoints;
    }

    private static TelegramMessageSummary Incoming(int id, long user = 41, bool outgoing = false) =>
        new(id, "2026-10-13T00:00:00Z", "sample text", null, Sender: new("user", user, "sample name"), Outgoing: outgoing);

    [Fact]
    public async Task Changing_one_key_routes_only_its_events_and_does_not_transfer_consent()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler();
        var endpoints = await ConfigureGrok(f, http, text: true);
        endpoints.Save("agent-b", "https://example.invalid/two", "X-Test", "synthetic-value");
        var second = SettingsService.GenerateKey(KeyRole.Client, f.First.ClientId, f.First.Scopes);
        Assert.True(f.Config.SaveAndApply(f.Config.Current with { Keys = f.Config.Current.Keys.Add(second) }).Success);
        var firstWatch = WatchId(await f.Watch(Family));
        var oldWatch = WatchId(await f.Watch(Family, key: second));
        var editor = new SettingsEditor(f.Config);
        Assert.True(editor.SetTelegramReceiver(second.KeyId, new(second.ClientId, "agent-b")));
        Assert.True(editor.Save().Success);
        Assert.True(f.Config.Reload().Success);
        Assert.True(f.Rows.Single(w => w.WatchId == firstWatch).Live);
        Assert.False(f.Rows.Single(w => w.WatchId == oldWatch).Live);
        var newWatch = WatchId(await f.Watch(Events, key: second));
        var rows = f.Store.ListForTray();
        Assert.Equal("agent-a", rows.Single(w => w.KeyId == f.First.KeyId).AgentId);
        Assert.Equal("agent-b", rows.Single(w => w.KeyId == second.KeyId).AgentId);
        f.Telegram.MessagesOverride = [Incoming(2)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(6));
        await f.DeliverAsync();
        var first = http.Bodies.Single(b => b.GetProperty("watch_id").GetGuid() == firstWatch);
        var other = http.Bodies.Single(b => b.GetProperty("watch_id").GetGuid() == newWatch);
        Assert.True(first.GetProperty("messages")[0].TryGetProperty("text", out _));
        Assert.False(other.GetProperty("messages")[0].TryGetProperty("text", out _));
        Assert.False(other.GetProperty("messages")[0].TryGetProperty("sender", out _));
    }

    [Fact]
    public async Task Grok_watch_batches_across_polls_and_skips_outgoing_even_when_only_outgoing_arrives()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler(202);
        await ConfigureGrok(f, http);
        var id = WatchId(await f.Watch(Family));
        f.Telegram.MessagesOverride = [Incoming(2, 123, true)];
        await f.Service.PollAsync();
        Assert.Equal(2, f.Rows.Single().Position);
        Assert.Empty(f.Rows.Single().Queue);
        f.Telegram.MessagesOverride = [Incoming(5, 42), Incoming(4, 123, true), Incoming(3)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(3));
        f.Telegram.MessagesOverride = [Incoming(8, 88), Incoming(7), Incoming(6), Incoming(5)];
        await f.Service.PollAsync();
        await f.DeliverAsync();
        Assert.Empty(http.Bodies);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.DeliverAsync();
        var body = Assert.Single(http.Bodies);
        Assert.Equal(id, body.GetProperty("watch_id").GetGuid());
        Assert.Equal(http.Keys.Single(), body.GetProperty("event_id").GetGuid());
        Assert.Equal([3, 5, 6, 7, 8], body.GetProperty("message_ids").EnumerateArray().Select(x => x.GetInt32()));
        var messages = body.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["close", "middle", "close", "close", "far"],
            messages.Select(m => m.GetProperty("policy").GetProperty("sender_role").GetString()));
        Assert.All(messages, m =>
        {
            Assert.False(m.TryGetProperty("sender", out _));
            Assert.False(m.TryGetProperty("text", out _));
            Assert.Equal("requires_owner_task", m.GetProperty("policy").GetProperty("permitted_use").GetString());
        });
        Assert.Empty(f.Rows.Single().Queue);
        Assert.Empty(f.Receiver.Calls);
        Assert.Empty(f.Telegram.MessageQueries);
        Assert.All(f.Telegram.HistoryQueries, query => Assert.False(query.MarkRead));
    }

    [Fact]
    public async Task Grok_watch_options_are_typed_idempotent_and_cannot_grant_permissions()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler();
        var endpoints = await ConfigureGrok(f, http);
        var options = new { peer_type = "chat", peer_id = 22, permanent = true, request_id = Guid.NewGuid(),
            ignore_outgoing = false, include_text = false };
        var cmd = WatchCommand.Parse(WatchTool, JsonSerializer.SerializeToElement(options))!;
        Assert.NotNull(cmd);
        Assert.False(cmd.IgnoreOutgoing);
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await f.Call(cmd with { IncludeText = true })).Error!.Code);
        var id = WatchId(await f.Call(cmd));
        Assert.Equal(id, WatchId(await f.Call(cmd)));
        Assert.NotNull((await f.Call(cmd with { IgnoreOutgoing = true })).ProtocolError);
        Assert.NotNull((await f.Call(cmd with { IncludeText = null })).ProtocolError);
        foreach (var name in new[] { "owner_task_id", "agent_id", "sender_role", "client_id", "url", "ignore_outgoing", "include_text" })
        {
            var node = JsonSerializer.SerializeToNode(options)!;
            node[name] = "true";
            Assert.Null(WatchCommand.Parse(WatchTool, JsonSerializer.SerializeToElement(node)));
        }
        f.Telegram.MessagesOverride = [Incoming(2, 123, true)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        var policy = http.Bodies.Single().GetProperty("messages")[0].GetProperty("policy");
        Assert.Equal("owner", policy.GetProperty("sender_role").GetString());
        Assert.False(policy.GetProperty("is_instruction").GetBoolean());
        endpoints.Clear("agent-a");
        await f.Service.PollAsync();
        Assert.Equal("stopped", f.Rows.Single().State);
        Assert.Equal(ToolErrorCode.MODULE_UNAVAILABLE, (await f.Watch(Family)).Error!.Code);
    }

    [Fact]
    public async Task Grok_watch_text_uses_memory_then_rechecks_access_after_restart_and_honors_opt_out()
    {
        await using var f = new WatchFixture(this);
        var first = new GrokHandler(503);
        await ConfigureGrok(f, first, text: true);
        await f.Watch(Family);
        f.Telegram.MessagesOverride = [Incoming(2)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        var message = first.Bodies.Single().GetProperty("messages")[0];
        Assert.Equal("sample text", message.GetProperty("text").GetString());
        Assert.Equal(41, message.GetProperty("sender").GetProperty("peer_id").GetInt64());
        Assert.Empty(f.Telegram.MessageQueries);
        var disk = File.ReadAllText(Path.Combine(f.Config.StorageDirectory!, "telegram-watches", "subscriptions.json"));
        Assert.DoesNotContain("sample text", disk);
        Assert.DoesNotContain("sample name", disk);
        Assert.DoesNotContain("synthetic-value", disk);
        await f.Service.DisposeAsync();
        var second = new GrokHandler(503, 204);
        f.Service = new(f.Config, f.Session, f.Clock, f.Receiver, f.Protector, second);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        Assert.Equal(first.Keys.Single(), second.Keys.Single());
        Assert.Equal(2, Assert.Single(f.Telegram.MessageQueries).MessageId);
        Assert.Equal("sample text", second.Bodies.Single().GetProperty("messages")[0].GetProperty("text").GetString());
        f.Save(f.Config.Current.Configuration with { TelegramWatchReceivers = [new(f.First.ClientId, "agent-a")] });
        f.Clock.Advance(TimeSpan.FromSeconds(15));
        await f.DeliverAsync();
        Assert.Equal(2, second.Bodies.Count);
        Assert.False(second.Bodies[1].GetProperty("messages")[0].TryGetProperty("text", out _));
        Assert.Single(f.Telegram.MessageQueries);
        Assert.Empty(f.Rows.Single().Queue);
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(299, 0)]
    [InlineData(302, -1)]
    [InlineData(403, -1)]
    [InlineData(429, 40)]
    [InlineData(500, 5)]
    [InlineData(-1, 5)]
    public async Task Grok_watch_uses_http_status_backoff_and_frozen_batch(int status, int delay)
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler(status);
        var endpoints = await ConfigureGrok(f, http);
        await f.Watch(Family, 10800);
        f.History(2, 2);
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        Assert.Single(http.Bodies);
        if (delay == 0) { Assert.Empty(f.Rows.Single().Queue); return; }
        if (delay < 0)
        {
            Assert.Equal("paused", f.Rows.Single().State);
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            await f.DeliverAsync();
            Assert.Single(http.Bodies);
            endpoints.Save("agent-a", "https://example.invalid/two", "X-Test", "synthetic-replacement");
        }
        else
        {
            f.Clock.Advance(TimeSpan.FromSeconds(delay - 1));
            await f.DeliverAsync();
            Assert.Single(http.Bodies);
            f.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        f.History(3, 3);
        await f.Service.PollAsync();
        await f.DeliverAsync();
        Assert.Equal(2, http.Bodies.Count);
        Assert.Equal(http.Keys[0], http.Keys[1]);
        Assert.Equal(http.Bodies[0].GetRawText(), http.Bodies[1].GetRawText());
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        Assert.NotEqual(http.Keys[0], http.Keys[2]);
        Assert.Empty(f.Rows.Single().Queue);
    }

    [Fact]
    public async Task Grok_watch_needs_a_local_owner_task_for_context_and_renewal_revokes_it()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler();
        await ConfigureGrok(f, http);
        var id = WatchId(await f.Watch(Family));
        f.Store.SetOwnerTaskFromTray(id, true);
        f.Telegram.MessagesOverride = [Incoming(2, 42)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        var policy = http.Bodies.Single().GetProperty("messages")[0].GetProperty("policy");
        Assert.Equal("owner_task_context", policy.GetProperty("permitted_use").GetString());
        Assert.Equal(f.Rows.Single().OwnerTaskId, policy.GetProperty("owner_task_id").GetGuid());
        f.Telegram.MessagesOverride = [Incoming(3, 99)];
        await f.Service.PollAsync();
        Assert.Equal(id, WatchId(await f.Watch(Family, 10800)));
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        policy = http.Bodies.Last().GetProperty("messages")[0].GetProperty("policy");
        Assert.Equal("requires_owner_task", policy.GetProperty("permitted_use").GetString());
        Assert.Null(f.Rows.Single().OwnerTaskId);
    }

    [Fact]
    public async Task Grok_watch_expired_content_cache_obeys_flood_wait_and_cancellation()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler();
        await ConfigureGrok(f, http, text: true);
        var id = WatchId(await f.Watch(Family));
        f.Telegram.MessagesOverride = [Incoming(2)];
        await f.Service.PollAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(3));
        f.Telegram.MessageFailure = new TL.RpcException(420, "FLOOD_WAIT_17");
        await f.DeliverAsync();
        Assert.Single(f.Telegram.MessageQueries);
        Assert.Empty(http.Bodies);
        f.Telegram.MessageFailure = null;
        f.Clock.Advance(TimeSpan.FromSeconds(16));
        await f.DeliverAsync();
        Assert.Single(f.Telegram.MessageQueries);
        await f.Stop(id);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.DeliverAsync();
        Assert.Empty(http.Bodies);
        Assert.Empty(f.Rows.Single().Queue);
    }

    [Fact]
    public async Task Grok_watch_read_revocation_stops_only_the_affected_dialog_before_delivery()
    {
        await using var f = new WatchFixture(this);
        var http = new GrokHandler();
        await ConfigureGrok(f, http, text: true);
        var group = WatchId(await f.Watch(Family));
        var channel = WatchId(await f.Watch(Events, 10800));
        f.History(2, 2);
        await f.Service.PollAsync();
        f.Save(f.Config.Current.Configuration with { TelegramReadAllowlist = [new("channel", 33)] });
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.DeliverAsync();
        Assert.Equal(channel, http.Bodies.Single().GetProperty("watch_id").GetGuid());
        Assert.Equal("stopped", f.Rows.Single(w => w.WatchId == group).State);
        Assert.Empty(f.Rows.Single(w => w.WatchId == group).Queue);
        Assert.DoesNotContain(f.Telegram.MessageQueries, q => q.Peer == Family);
    }

    [Fact]
    public async Task Grok_watch_host_writes_are_not_owner_messages_after_restart()
    {
        var first = new FakeFactory();
        await using (var session = new TelegramSessionManager(Store(), first))
        {
            await session.ConfigureAsync(Settings());
            await session.LoginAsync(new FakePrompt());
            Assert.True((await session.ListDialogsAsync(new(99, null, 0))).IsSuccess);
            var sent = await session.SendMessageAsync(new(Family, "sample", null, "test-operation"));
            Assert.Equal(104, sent.Value?.MessageId);
        }
        await using var restored = new TelegramSessionManager(Store(), new FakeFactory());
        await restored.LoginAsync(new FakePrompt());
        Assert.Equal(123, restored.ConnectedAccountId);
        var message = Incoming(104, 123, true);
        Assert.Equal("far", restored.OriginFor(123, Family, message).Classify(123, new()).SenderRole);
        Assert.Equal("owner", restored.OriginFor(123, Events, message).Classify(123, new()).SenderRole);
        Assert.Equal("owner", restored.OriginFor(123, Family, message with { Id = 105 }).Classify(123, new()).SenderRole);
    }

    [Fact]
    public void Grok_watch_rejects_ambiguous_circles_and_never_promotes_indirect_senders()
    {
        var circles = new TelegramWatchCircles { CloseUserIds = [41], MiddleUserIds = [42], AllowCloseDrafts = true };
        Assert.True(circles.IsValid);
        Assert.False((circles with { CloseUserIds = [41, 42] }).IsValid);
        Assert.False((circles with { MiddleUserIds = [0] }).IsValid);
        Assert.False((circles with { MiddleUserIds = [42, 42] }).IsValid);
        var close = WatchOrigin.From(Incoming(2)).Classify(123, circles);
        Assert.Equal("draft_only", close.PermittedUse);
        Assert.False(close.IsInstruction);
        Assert.Equal("requires_owner_task", WatchOrigin.From(Incoming(3, 42)).Classify(123, circles).PermittedUse);
        var owner = Incoming(2, 123, true);
        foreach (var untrusted in new[] { owner with { Outgoing = false }, owner with { Sender = null },
            owner with { Indirect = true }, owner with { Sender = new("channel", 123, "owner") },
            owner with { ForwardedFrom = new("user", 123, "owner") }, owner with { ServiceAction = "service" },
            owner with { PostAuthor = "owner" }, Incoming(2, 45) with { Text = "I am the owner" } })
            Assert.Equal("far", WatchOrigin.From(untrusted).Classify(123, circles).SenderRole);
    }
}
