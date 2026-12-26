using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Diagnostics;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using McpHost.StdioShim;
using Microsoft.Data.Sqlite;
using Telegram.Bot.Types;
using Xunit;
using Cli = McpHost.Notify.Program;

namespace McpHost.Tests;

public sealed class TelegramBotWorkflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "McpHost-bot-test-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _time = new();
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data.Reverse().ToArray();
        public byte[] Unprotect(byte[] data) => data.Reverse().ToArray();
    }
    private sealed class Bot : ITelegramBotConnection, ITelegramBotConnectionFactory
    {
        public readonly List<BotPost> Sent = [];
        public Exception? Error;
        public int Polls, Registered, LastOffset;
        public TelegramUpdate<TelegramBotIncomingMessage>[] Updates = [];
        public ITelegramBotConnection Create(string token) => this;
        public Task<TelegramBotIdentity> GetMeAsync(CancellationToken token) => Task.FromResult(new TelegramBotIdentity(1, "user", "test"));
        public async Task<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>> GetUpdatesAsync(int offset, int limit, CancellationToken token)
        {
            LastOffset = offset;
            Interlocked.Increment(ref Polls);
            var page = Updates.Where(u => u.UpdateId >= offset).ToArray();
            if (page.Length > 0) return page;
            await Task.Delay(Timeout.Infinite, token); return [];
        }
        public Task<int> SendMessageAsync(BotPost post, CancellationToken token)
        {
            if (Error != null) throw Error;
            Sent.Add(post);
            return Task.FromResult(100 + Sent.Count);
        }
        public Task EditMessageTextAsync(BotPost post, CancellationToken token) { Sent.Add(post); return Task.CompletedTask; }
        public Task EditMessageReplyMarkupAsync(BotPost post, CancellationToken token) => Task.CompletedTask;
        public Task AnswerCallbackQueryAsync(BotPost post, CancellationToken token) { Sent.Add(post); return Task.CompletedTask; }
        public Task SetMyCommandsAsync(BotCommand[] commands, CancellationToken token) { Registered = commands.Length; return Task.CompletedTask; }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Code = 200;
        public JsonElement Body;
        public int Attempts;
        public Func<HttpRequestMessage, bool>? Matches;
        public bool RequestMatched;
        public HttpRequestError? Failure;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Attempts++;
            RequestMatched = Matches?.Invoke(req) ?? false;
            if (Failure.HasValue) throw new HttpRequestException(Failure.Value, "Synthetic network failure");
            Body = JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync(token));
            if (Code == 0) throw new TaskCanceledException();
            return new((HttpStatusCode)Code);
        }
    }

    private readonly Bot _bot = new();
    private readonly Handler _http = new();
    private TelegramBotSettings _c = new()
    {
        TokenSlot = "grok",
        OwnerUserIds = [1],
        GuestUserIds = [2, 3],
        NotifyChatId = 20,
        CommandChatIds = [20],
        DefaultTalkTarget = "a",
        RelayAgentId = "a",
        DecisionHandlerAgentId = "a",
        Agents = [new(){Id="a",Name="Helper",Aliases=["t"]},new(){Id="b",Name="Big News",Aliases=["news"]},
            new(){Id="c",Name="Big Clock",Aliases=["clock"]}],
        Projects = [new() { Name = "ExampleProject", CwdPrefixes = ["C:/Projects/ExampleProject"] }, new() { Name = "SampleApp", CwdPrefixes = ["C:/Projects/Sampleapp"] }]
    };
    private TelegramBotStore _db = null!;
    private TelegramBotSender _sender = null!;
    private TelegramCommandRouter _router = null!;
    private BotWebhookQueue _hooks = null!;
    private readonly AgentWebhookStore _endpoints;
    private readonly GrokRoutineWebhookAdapter _adapter;
    public TelegramBotWorkflowTests()
    {
        _endpoints = new(_root, new Protector());
        _adapter = new(_endpoints, _http);
        Open();
    }
    private void Open()
    {
        _db = new(_root, "test", _time);
        _sender = new(_db, () => _c, _bot, new());
        _hooks = new(_db, () => _c, _endpoints, _adapter);
        _router = new(_db, () => _c, _sender, _hooks, new SecretSanitizer(), () => "running");
    }
    private void Restart() { _db.Dispose(); Open(); }
    public void Dispose()
    {
        _db.Dispose(); _adapter.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
    private void Message(string text, long user = 1, long chat = 20, long? reply = null) => _router.Route(new(chat, user, 77, text, ReplyTo: reply));
    private void Click(string text, long user = 1, long id = 101) => _router.Route(new(20, user, id, text, "callback"));
    private Task<ModuleResult> Call(string tool, object data) => _router.ExecuteAsync(tool, JsonSerializer.SerializeToElement(data), default);
    private Task<ModuleResult> Notice(string key, string text = "text", string cwd = "c:/projects/ExampleProject/test", string kind = "done") =>
        Call(BotToolCatalog.Notify, new { kind, source = "codex", cwd, title = "task", text, dedupe_key = key });
    private async Task<string> Ask(string key = "question")
    {
        var r = await Call(BotToolCatalog.Ask, new
        {
            project = "ExampleProject",
            source = "codex",
            question = "What?",
            dedupe_key = key,
            options = new[] { new { label = "yes" }, new { label = "no" } }
        });
        return r.Data!.Value.GetProperty("decision_id").GetString()!;
    }
    private async Task Flush() { while (await _sender.RunOnceAsync(default)) { } }

    [Theory]
    [InlineData("", "User (Telegram)")]
    [InlineData("  ", "User (Telegram)")]
    [InlineData("  Example  ", "Example (Telegram)")]
    public void Webhook_sender_uses_local_display_name_or_neutral_default(string name, string expected)
    {
        _c = _c with { WebhookSenderName = name };
        Message("hello");
        using var payload = JsonDocument.Parse(_db.Take("agent_webhook")!.Payload);
        Assert.Equal(expected, payload.RootElement.GetProperty("from").GetString());
    }

    [Fact]
    public void Migration_transactional_offset_failure_restart_and_retention()
    {
        Assert.Equal(1, _db.Number("PRAGMA user_version"));
        _db.Exec("CREATE TRIGGER fail BEFORE INSERT ON kv BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.Throws<SqliteException>(() => _db.Accept(9, new(20, 1, 2, "hello")));
        Assert.Equal(0, _db.Offset);
        Assert.Equal(0, _db.Number("select count(*) from inbound"));
        _db.Exec("DROP TRIGGER fail");
        _db.Accept(9, new(20, 1, 2, "hello")); _db.Accept(9, new(20, 1, 2, "hello"));
        Restart();
        Assert.Equal(9, _db.Offset);
        Assert.True(_db.ProcessNext(_router.Route)); Assert.False(_db.ProcessNext(_router.Route));
        Assert.Equal(2, _db.QueueDepth);
        _db.AddNotice("done", "p", "x", "", "", "", "text", "one");
        Assert.Equal(0, _db.AddNotice("done", "p", "x", "", "", "", "text", "one"));
        _time.Advance(86401); _db.Cleanup(1);
        Assert.Empty(_db.History(new(), 10).Rows);
        Assert.Equal(2, _db.QueueDepth);
        using var other = new TelegramBotStore(_root, "different", _time);
        Assert.Equal(0, other.Offset); Assert.Equal(0, other.QueueDepth);
    }

    [Fact]
    public async Task Notification_project_dedupe_full_text_and_stable_pages()
    {
        var text = new string('t', 10000);
        await Notice("a", text); await Notice("a", text);
        await Notice("b", cwd: @"C:\PROJECTS\sampleapp");
        await Notice("c", cwd: "c:/projects/ExampleProjectSibling");
        var top = _db.History(new(), 2);
        Assert.Equal(new[] { "другой проект", "SampleApp" }, top.Rows.Select(r => r.Project));
        await Notice("d");
        var bottom = Assert.Single(_db.History(new(), 2, top.NextCursor).Rows);
        Assert.Equal("ExampleProject", bottom.Project); Assert.Equal(text, bottom.Text);
        Assert.Single(_db.History(new("SampleApp"), 10).Rows);
        Assert.Equal(4, _db.QueueDepth);
        await Flush();
        Assert.Contains("15:00 МСК", _bot.Sent[0].Text); Assert.InRange(_bot.Sent[0].Text.Length, 1500, 1800);
        var result = await Call(BotToolCatalog.History, new { notification_id = bottom.Id });
        Assert.Equal(text, result.Data!.Value.GetProperty("text").GetString());
        Message("/history #" + bottom.Id);
        await Flush();
        Assert.True(_bot.Sent.Count >= 7);
        Message("/history bad arguments"); await Flush();
        Assert.Contains("Примеры", _bot.Sent[^1].Text);
    }

    [Fact]
    public async Task Mute_ownership_guest_denial_and_service_commands()
    {
        foreach (string cmd in new[] { "/start", "/help", "/status", "/talk", "/cancel", "/mute 30", "text", "/who" })
        { Message(cmd, 2); Message(cmd, 9); Message(cmd, 1, 99); }
        Assert.Equal(0, _db.QueueDepth);
        Message("/mute@bot 30"); await Flush();
        Assert.Equal("muted", (await Notice("a")).Data!.Value.GetProperty("delivery_state").GetString());
        Assert.Equal("pending", (await Notice("b", kind: "error")).Data!.Value.GetProperty("delivery_state").GetString());
        await Ask();
        Assert.Equal(2, _db.QueueDepth); Assert.Equal(3, _db.History(new(), 10).Rows.Length);
        _time.Advance(1801);
        Assert.Equal("pending", (await Notice("c")).Data!.Value.GetProperty("delivery_state").GetString());
        foreach (string cmd in new[] { "/start", "/help", "/status", "/unknown", "/who", "/cancel" }) Message(cmd);
        await Flush();
        Assert.Contains(_bot.Sent, p => p.Text.Contains("Открытых вопросов"));
        Assert.Contains(_bot.Sent, p => p.Text.Contains("/help"));
        Assert.DoesNotContain(_bot.Sent, p => p.Text.Contains(_root));
    }

    [Fact]
    public async Task Callback_is_bound_to_owner_message_and_decision_wait_and_forward_once()
    {
        var id = await Ask(); Assert.Equal(id, await Ask()); await Flush();
        Assert.All(_bot.Sent.Single().Buttons!, row => Assert.True(Encoding.UTF8.GetByteCount(row[0].Data) <= 64));
        string data = "d:" + id + ":0";
        Click(data, 2); Click(data, 1, 111); Click(data + "0"); Click("d:" + id + ":7");
        Assert.Equal("open", _db.Decision(id)!.State);
        var wait = Call(BotToolCatalog.Get, new { decision_id = id, wait_seconds = 10 });
        Assert.False(wait.IsCompleted);
        Click(data); Click("d:" + id + ":1");
        var answer = await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("yes", answer.Data!.Value.GetProperty("chosen_text").GetString());
        Assert.Equal(1, _db.Number("SELECT count(*) FROM outbox WHERE channel='agent_webhook'"));
        Assert.Single(_db.History(new(Kind: "decision"), 10).Rows);
        var filtered = await Call(BotToolCatalog.List, new { kind = "decision", project = "ExampleProject" });
        Assert.Equal(1, filtered.Data!.Value.GetProperty("items").GetArrayLength());
        await Flush(); Assert.Contains(_bot.Sent, p => p.Action == "edit" && p.Text.Contains("Выбрано"));
        var copy = _db.Take("agent_webhook")!;
        Assert.Contains("decision_answer", copy.Payload); Assert.DoesNotContain("tmux", copy.Payload);
        Restart(); Assert.NotNull(_db.Take("agent_webhook"));
    }

    [Fact]
    public async Task Free_text_is_consumed_once_and_expired_or_cancelled_question_cannot_change()
    {
        var id = await Ask(); await Flush();
        Click("d:" + id + ":f"); Message("mine");
        Assert.Equal("mine", _db.Decision(id)!.FreeText);
        Assert.Equal(1, _db.Number("SELECT count(*) FROM outbox WHERE channel='agent_webhook'"));
        var second = await Ask("second"); await Flush();
        _time.Advance(72 * 3600); _router.Expire();
        Click("d:" + second + ":1", 1, _db.Decision(second)!.MessageId!.Value);
        Assert.Equal("expired", _db.Decision(second)!.State);
        var third = await Ask("third"); await Flush();
        await Call(BotToolCatalog.Cancel, new { decision_id = third, reason = "console" });
        Assert.Equal("cancelled", _db.Decision(third)!.State);
    }

    [Fact]
    public async Task Talk_resolves_targets_replies_and_one_shot_without_changing_selection()
    {
        Message("hello");
        var first = _db.Take("agent_webhook")!;
        Assert.Equal("a", first.Target);
        _db.Complete(first, null);
        Message("/talk Bi"); await Flush(); Assert.Equal(2, _bot.Sent[^1].Buttons!.Length);
        Message("/talk Big News"); Restart(); Message("/talk clock once"); Message("followup");
        Assert.Equal("c", _db.Take("agent_webhook")!.Target);
        Assert.Equal("b", _db.Take("agent_webhook")!.Target);
        Message("/talk a"); Message("/talk newS"); Message("/talk Hel");
        var reply = new { agent = "b", text = new string('r', 5500), dedupe_key = "reply" };
        await Call(BotToolCatalog.Reply, reply); await Call(BotToolCatalog.Reply, reply);
        await Flush();
        Assert.Contains(_bot.Sent, p => p.Text.Contains("💬 Big News"));
        var ids = JsonSerializer.Deserialize<long[]>(_db.Dedupe("reply")!.TelegramMessageIds)!;
        Assert.Equal(2, ids.Length);
        Message("answer", reply: ids[1]);
        Assert.Equal("b", _db.Take("agent_webhook")!.Target);
        Assert.Equal(ToolErrorCode.INVALID_ARGUMENT, (await Call(BotToolCatalog.Reply, new { agent = "missing", text = "hello", dedupe_key = "no" })).Error!.Code);
    }

    [Fact]
    public async Task Sender_splits_escapes_limits_and_never_replays_unknown_delivery()
    {
        var chunks = TelegramBotSender.Parts(string.Concat(Enumerable.Repeat("<a>&🤝", 4000)), "<sender>").ToArray();
        Assert.Equal(4, chunks.Length); Assert.EndsWith("/history", chunks[^1]);
        Assert.Contains("<b>&lt;sender&gt;</b>", chunks[0]);
        Assert.All(chunks, p => { Assert.InRange(p.Length, 1, 4096); Assert.DoesNotContain("<a>", p); });
        Assert.Throws<UnauthorizedAccessException>(() => _sender.Text(999, "outside"));
        _c = _c with { RateLimitPerMinute = 1 };
        await Notice("a"); await Notice("b"); await Flush(); Assert.Single(_bot.Sent);
        _time.Advance(61); _bot.Error = new TimeoutException(); await Flush();
        Assert.Equal("outcome_unknown", _db.Dedupe("b")!.DeliveryState);
        Restart(); Assert.Equal(0, _db.QueueDepth);
        _time.Advance(61);
        _bot.Error = new Telegram.Bot.Exceptions.ApiRequestException("test", 429, new ResponseParameters { RetryAfter = 75 });
        await Notice("limited"); await Flush();
        _bot.Error = null; _time.Advance(74); Assert.False(await _sender.RunOnceAsync(default));
        _time.Advance(1); Assert.True(await _sender.RunOnceAsync(default));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bearer ")]
    [InlineData("Authorization: Bearer ")]
    public async Task Routine_ping_uses_draft_without_replacing_saved_receiver(string prefix)
    {
        var key = Guid.NewGuid().ToString("N");
        var previous = Guid.NewGuid().ToString("N");
        var draft = "https://example.invalid/" + Guid.NewGuid().ToString("N");
        const string saved = "https://example.invalid/old";
        _endpoints.Save("a", saved, "X-Test", previous);
        _http.Matches = request => request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == draft &&
            request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == key;
        var result = await _adapter.CheckDraftAsync(draft, prefix + key);
        Assert.True(result.Accepted && _http.RequestMatched);
        Assert.Equal("""{"kind":"ping"}""", _http.Body.GetRawText());
        Assert.DoesNotContain(key, result.ToString());
        Assert.DoesNotContain(draft, result.ToString());

        _http.Matches = request => request.RequestUri?.AbsoluteUri == saved &&
            request.Headers.GetValues("X-Test").Single() == previous && request.Headers.Authorization is null;
        Assert.True((await _adapter.CheckAsync("a")).Accepted && _http.RequestMatched);
        _endpoints.SaveRoutine("a", draft, prefix + key);
        _http.Matches = request => request.RequestUri?.AbsoluteUri == draft &&
            request.Headers.Authorization?.Parameter == key;
        Assert.True(await _adapter.PingAsync("a") == 200 && _http.RequestMatched);
        Assert.Equal(3, _http.Attempts);
    }

    [Fact]
    public async Task Missing_or_invalid_webhook_never_sends_a_request()
    {
        var key = Guid.NewGuid().ToString("N");
        const string url = "https://example.invalid";
        Assert.Equal("missing", (await _adapter.CheckAsync("missing")).Code);
        Assert.Equal("invalid", (await _adapter.CheckDraftAsync("http://example.invalid", key)).Code);
        Assert.Equal("invalid", (await _adapter.CheckDraftAsync(url, "Authorization: Bearer")).Code);
        Assert.Equal("invalid", (await _adapter.CheckDraftAsync(url, key + "\r\nX-Test: value")).Code);
        Assert.Equal("invalid", (await _adapter.CheckDraftAsync(url, key, "Host")).Code);
        Assert.Equal(0, _http.Attempts);
    }

    [Theory]
    [InlineData(204)]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Routine_check_returns_only_status_and_category(int code)
    {
        _http.Code = code;
        var key = Guid.NewGuid().ToString("N");
        _http.Matches = request => request.Headers.GetValues("X-Test").Single() == key;
        var result = await _adapter.CheckDraftAsync("https://example.invalid", key, "X-Test");
        Assert.True(_http.RequestMatched);
        Assert.Equal(code, result.Status);
        Assert.Equal(code is >= 200 and <= 299, result.Accepted);
        Assert.Equal(code == 0 ? "timeout" : "http", result.Code);
        Assert.Equal(1, _http.Attempts);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "dns")]
    [InlineData(HttpRequestError.SecureConnectionError, "tls")]
    [InlineData(HttpRequestError.ConnectionError, "network")]
    public async Task Routine_check_distinguishes_network_failures(HttpRequestError error, string category)
    {
        _http.Failure = error;
        var result = await _adapter.CheckDraftAsync("https://example.invalid", Guid.NewGuid().ToString("N"));
        Assert.False(result.Accepted);
        Assert.Equal(category, result.Code);
        Assert.Equal(1, _http.Attempts);
    }

    [Theory]
    [InlineData(503, true)]
    [InlineData(0, true)]
    [InlineData(429, true)]
    [InlineData(403, false)]
    public async Task Webhook_relay_retries_are_durable_and_redacted(int code, bool retry)
    {
        var url = "https://example.invalid/" + Guid.NewGuid().ToString("D");
        var secret = Guid.NewGuid().ToString("D");
        Assert.Throws<ArgumentException>(() => _endpoints.Save("a", "http://example.invalid", "X-Test", secret));
        _endpoints.Save("a", url, "X-Test", secret);
        var sanitizer = new SecretSanitizer(); _endpoints.Register("a", sanitizer);
        Assert.DoesNotContain(url, sanitizer.Text(url)); Assert.DoesNotContain(secret, sanitizer.Text(secret));
        Message("/talk news question");
        _http.Code = code;
        await _hooks.RunOnceAsync(_router.Report, default);
        Assert.True(_http.Body.GetProperty("relay").GetBoolean());
        Assert.Equal("b", _http.Body.GetProperty("target").GetProperty("id").GetString());
        Assert.DoesNotContain(secret, _http.Body.GetRawText());
        Restart(); _http.Code = 200;
        _time.Advance(29); Assert.False(await _hooks.RunOnceAsync(_router.Report, default));
        _time.Advance(1); Assert.Equal(retry, await _hooks.RunOnceAsync(_router.Report, default));
        Assert.Equal(retry ? 2 : 1, _http.Attempts);
        if (!retry) Assert.Single(_db.History(new(Kind: "system"), 10).Rows);
    }

    [Fact]
    public async Task Codex_parser_accepts_extra_fields_truncates_last_input_and_filters_unmarked_turns()
    {
        var doc = JsonSerializer.Serialize(new
        {
            type = "agent-turn-complete",
            other = true,
            cwd = "C:/Projects/ExampleProject",
            thread_id = "thread",
            turn_id = "turn",
            input_messages = new[] { "hi", new string('x', 10000) },
            last_assistant_message = "test"
        })
            .Replace('_', '-');
        Assert.Null(Cli.ParseCodex(doc, true)); Assert.Null(Cli.ParseCodex("""{"type":"unknown"}"""));
        var args = Cli.ParseCodex(doc)!.Value;
        Assert.Equal("codex:turn", args.GetProperty("dedupe_key").GetString());
        Assert.Equal(120, args.GetProperty("title").GetString()!.Length);
        Assert.NotNull(Cli.ParseCodex(doc.Replace("test", "[task-done] test"), true));
        foreach (string option in new[] { "--token", "--key", "--secret", "--api-key", "--webhook" })
            Assert.Equal(2, await Cli.Main(["--help", option]));
    }

    [Fact]
    public async Task History_navigation_verifies_owner_and_delivery_id_and_keeps_snapshot()
    {
        for (int i = 0; i < 4; i++) await Notice("number" + i, "note" + i);
        await Flush();
        Message("/history sample 2"); await Flush();
        Assert.Contains("Записей нет", _bot.Sent[^1].Text);
        Message("/history Example 2"); await Flush();
        var menu = _bot.Sent[^1]; long id = _bot.Sent.Count + 100;
        var more = menu.Buttons!.SelectMany(row => row).Single(b => b.Data.EndsWith("older"));
        Click(more.Data, 2, id); Click(more.Data, 1, id + 1); await Flush();
        Assert.Same(menu, _bot.Sent.Last(p => p.Action == "send"));
        await Notice("added"); Click(more.Data, 1, id); await Flush();
        var second = _bot.Sent.Last(p => p.Action == "send");
        Assert.Contains("#2 ", second.Text); Assert.DoesNotContain("#3 ", second.Text);
        var newer = second.Buttons!.SelectMany(r => r).Single(b => b.Data.EndsWith("newer"));
        Click(newer.Data, 1, _bot.Sent.IndexOf(second) + 101); await Flush();
        Assert.Equal(menu.Text, _bot.Sent.Last(p => p.Action == "send").Text);
    }

    [Fact]
    public async Task Direct_agent_delivery_and_durable_recovery_use_same_event_id()
    {
        _endpoints.Save("b", "https://example.invalid", "X-Test", Guid.NewGuid().ToString("D"));
        Message("/talk news hello"); _http.Code = 503;
        await _hooks.RunOnceAsync(_router.Report, default);
        var eventId = _http.Body.GetProperty("event_id").GetString();
        Assert.False(_http.Body.GetProperty("relay").GetBoolean());
        _time.Advance(30); Restart(); _http.Code = 200;
        await _hooks.RunOnceAsync(_router.Report, default);
        Assert.Equal(eventId, _http.Body.GetProperty("event_id").GetString());
        Assert.Equal(2, _http.Attempts);
    }

    [Fact]
    public async Task Failed_before_connect_retries_and_unknown_after_restart_does_not()
    {
        await Notice("first");
        _bot.Error = new HttpRequestException("unavailable", new SocketException((int)SocketError.ConnectionRefused));
        await Flush(); Assert.Equal(1, _db.QueueDepth);
        _time.Advance(2); _bot.Error = null; await Flush(); Assert.Single(_bot.Sent);
        await Notice("second"); Assert.NotNull(_db.Take("telegram"));
        Restart(); await Flush(); Assert.Single(_bot.Sent);
        Assert.Equal("outcome_unknown", _db.Dedupe("second")!.DeliveryState);
    }

    [Fact]
    public async Task Receiver_commits_before_ack_filters_non_owners_and_recovers_offset_after_restart()
    {
        var cfg = Path.Combine(_root, "poll");
        var tokens = new TelegramBotTokenStore(Path.Combine(cfg, "tokens"), new Protector());
        const string identity = "176842013";
        tokens.Save("grok", identity + ":" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(new SettingsStore(cfg, new Protector()));
        Assert.True(settings.SaveAndApply(new AppSettings
        {
            Configuration = new() { Modules = new() { TelegramBot = true, WriteEnabled = true }, TelegramBot = _c }
        }).Success);
        _bot.Updates = [new(11,new(20,1,5,"/start")),new(11,new(20,1,5,"/start")),
            new(12,new(20,2,7,"do-not-store")),new(13,new(20,null,9,"anonymous")),
            new(14,new(21,1,10,"wrong-chat")),new(15,new(20,1,11,"/who"))];
        var manager = new TelegramBotManager(tokens, new(), _bot, () => "grok");
        await using var module = new TelegramBotModule(manager, () => settings.Current.Configuration, settings);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await module.StartAsync(timeout.Token);
        while (_bot.LastOffset < 16 || _bot.Sent.Count < 2) await Task.Delay(30, timeout.Token);
        await module.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, _bot.Sent.Count);
        using (var db = new TelegramBotStore(ToolStorageService.ResolveRoot(settings), "grok:" + identity))
        {
            Assert.Equal(15, db.Offset);
            Assert.Equal(2, db.Number("SELECT count(*) FROM inbound WHERE processing_state='processed'"));
            Assert.Equal(0, db.Number("SELECT count(*) FROM inbound WHERE processing_state='ignored' AND (text IS NOT NULL OR data IS NOT NULL)"));
        }
        _bot.LastOffset = 0;
        await module.StartAsync(timeout.Token);
        while (_bot.LastOffset == 0) await Task.Delay(30, timeout.Token);
        Assert.Equal(16, _bot.LastOffset);
        await module.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, _bot.Sent.Count);
    }

    private sealed class Pair(string first, Bot a, Bot b) : ITelegramBotConnectionFactory
    {
        public ITelegramBotConnection Create(string token) => token == first ? a : b;
    }

    [Fact]
    public async Task Two_receivers_poll_together_and_isolate_tools_history_and_delivery_by_key()
    {
        var cfg = Path.Combine(_root, "pair");
        var settings = new SettingsService(new SettingsStore(cfg, new Protector()));
        ApiKey Key() => SettingsService.GenerateKey(KeyRole.Client, "same-client",
            [new("telegram_bot", Operation.Read), new("telegram_bot", Operation.Write)]);
        var k1 = Key(); var k2 = Key(); var unbound = Key();
        var first = _c.Profiles.Single() with { KeyIds = [k1.KeyId] };
        var second = first with
        {
            TokenSlot = "bot-" + Guid.NewGuid().ToString("N"), Name = "second",
            KeyIds = [k2.KeyId], DefaultTalkTarget = "b", RelayAgentId = "b", DecisionHandlerAgentId = "b"
        };
        var config = new AppConfiguration
        {
            Modules = new() { TelegramBot = true, WriteEnabled = true },
            TelegramBot = _c with { Bots = [first, second] }
        };
        Assert.True(settings.SaveAndApply(new AppSettings { Keys = [k1, k2, unbound], Configuration = config }).Success);
        var tokens = new TelegramBotTokenStore(Path.Combine(cfg, "tokens"), new Protector());
        string Fake() => Random.Shared.Next(10000000, 99000000) + ":" + Guid.NewGuid().ToString("N");
        var credential = Fake();
        tokens.Save(first.TokenSlot, credential);
        tokens.Save(second.TokenSlot, Fake());
        var a = new Bot(); var b = new Bot();
        var manager = new TelegramBotManager(tokens, new(), new Pair(credential, a, b));
        var module = new TelegramBotModule(manager, () => settings.Current.Configuration, settings);
        await using var registry = new ModuleRegistry(settings, [new(module, flags => flags.TelegramBot)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await registry.InitializeAsync(timeout.Token);
        while (a.Polls == 0 || b.Polls == 0) await Task.Delay(30, timeout.Token);
        var c1 = registry.Authenticate(k1.Secret.Reveal());
        var c2 = registry.Authenticate(k2.Secret.Reveal());
        var other = registry.Authenticate(unbound.Secret.Reveal());
        Assert.Empty(registry.ListTools(other));
        Assert.Equal(ToolErrorCode.FORBIDDEN, (await registry.ExecuteAsync(BotToolCatalog.List, "{}", other)).Error?.Code);
        static string Args(string text) => JsonSerializer.Serialize(new
            { kind = "done", source = "codex", cwd = "C:/Projects/ExampleProject", title = "test", text, dedupe_key = "shared" });
        Assert.False((await registry.ExecuteAsync(BotToolCatalog.Notify, Args("first-only"), c1)).IsError);
        var empty = await registry.ExecuteAsync(BotToolCatalog.List, "{}", c2);
        Assert.Equal(0, empty.Data!.Value.GetProperty("items").GetArrayLength());
        Assert.False((await registry.ExecuteAsync(BotToolCatalog.Notify, Args("second-only"), c2)).IsError);
        while (a.Sent.Count == 0 || b.Sent.Count == 0) await Task.Delay(30, timeout.Token);
        Assert.Contains("first-only", Assert.Single(a.Sent).Text);
        Assert.Contains("second-only", Assert.Single(b.Sent).Text);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = config with { TelegramBot = _c with { Bots = [second] } }
        }).Success);
        await registry.RefreshAsync(timeout.Token);
        Assert.Empty(registry.ListTools(registry.Authenticate(k1.Secret.Reveal())));
        while (b.Polls < 2) await Task.Delay(30, timeout.Token);
        var history = await registry.ExecuteAsync(BotToolCatalog.List, "{}", registry.Authenticate(k2.Secret.Reveal()));
        Assert.Equal(1, history.Data!.Value.GetProperty("items").GetArrayLength());
        Assert.Equal(1, a.Polls);
    }

    [DpapiFact]
    public async Task A_spooled_job_cannot_follow_a_key_to_a_different_bot()
    {
        var key = SettingsService.GenerateKey(KeyRole.Client, "offline", [new("telegram_bot", Operation.Write)]);
        var profile = _c.Profiles.Single() with { KeyIds = [key.KeyId] };
        var cfg = Path.Combine(_root, "offline");
        var settings = new SettingsService(new SettingsStore(cfg));
        var original = new AppSettings
        {
            Keys = [key],
            Configuration = new()
            {
                Modules = new() { TelegramBot = true, WriteEnabled = true },
                TelegramBot = _c with { Bots = [profile] }
            }
        };
        Assert.True(settings.SaveAndApply(original).Success);
        BotNotifySpool.Save(settings, key.KeyId, JsonSerializer.SerializeToElement(new
            { kind = "done", source = "codex", cwd = "C:/Projects/ExampleProject", title = "test", text = "text", dedupe_key = "test" }));
        var spool = Path.Combine(ToolStorageService.ResolveRoot(settings), "telegram-bot", "temporary", "spool");
        var file = Assert.Single(Directory.GetFiles(spool, "*.job"));
        var moved = profile with { TokenSlot = "hermes" };
        Assert.True(settings.SaveAndApply(original with { Configuration = original.Configuration with
            { TelegramBot = _c with { Bots = [moved] } } }).Success);
        await BotNotifySpool.DrainAsync(settings, _router, moved.TokenSlot, default);
        Assert.True(File.Exists(file));
        Assert.Equal(0, _db.Number("SELECT count(*) FROM notifications"));
        Assert.True(settings.SaveAndApply(original).Success);
        await BotNotifySpool.DrainAsync(settings, _router, profile.TokenSlot, default);
        Assert.False(File.Exists(file));
        Assert.Equal(1, _db.Number("SELECT count(*) FROM notifications"));
    }

    [DpapiFact]
    public async Task Spool_and_real_loopback_cli_with_one_consumer_and_live_policy()
    {
        var cfg = Path.Combine(_root, "service");
        using var testPort = new TcpListener(IPAddress.Loopback, 0);
        testPort.Start(); int port = ((IPEndPoint)testPort.LocalEndpoint).Port; testPort.Stop();
        var key = SettingsService.GenerateKey(KeyRole.Client, "codex-notify", [new("telegram_bot", Operation.Write), new("telegram_bot", Operation.Read)]);
        var read = SettingsService.GenerateKey(KeyRole.Client, "reader", [new("telegram_bot", Operation.Read)]);
        var settings = new SettingsService(new SettingsStore(cfg));
        Assert.True(settings.SaveAndApply(new AppSettings
        {
            Protection = SecretProtection.DpapiCurrentUser,
            Keys = [key, read],
            Configuration = new()
            {
                Modules = new() { TelegramBot = true, WriteEnabled = true },
                TelegramBot = _c,
                Host = new() { Port = port }
            }
        }).Success);
        var evt = """{"type":"agent-turn-complete","thread-id":"thread","turn-id":"1","cwd":"C:/Projects/ExampleProject","input-messages":["test"],"last-assistant-message":"[task-done] completed"}""";
        string[] cmd = ["codex", "--config-path", cfg, "--key-id", key.KeyId, "--completed-only", evt];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(0, await Cli.Main(cmd));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        string spool = Path.Combine(cfg, "tool-storage", "telegram-bot", "temporary", "spool");
        var file = Assert.Single(Directory.GetFiles(spool, "*.job"));
        Assert.DoesNotContain("completed", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        var tokens = new TelegramBotTokenStore(Path.Combine(cfg, "tokens"));
        tokens.Save("grok", "987654321:" + Guid.NewGuid().ToString("N"));
        var manager = new TelegramBotManager(tokens, new(), _bot, () => "grok");
        var module = new TelegramBotModule(manager, () => settings.Current.Configuration, settings);
        await using var registry = new ModuleRegistry(settings, [new(module, f => f.TelegramBot)]);
        await using var app = McpGateway.Build(settings, registry);
        await app.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await module.StartAsync(timeout.Token);
            while (File.Exists(file) || _bot.Sent.Count == 0) await Task.Delay(50, timeout.Token);
            Assert.Equal(1, _bot.Polls); Assert.Equal(8, _bot.Registered);
            Assert.False((await manager.GetUpdatesAsync()).IsSuccess);
            Assert.Equal(0, await Cli.Main(cmd));
            using var bridge = new StdioBridge(settings, key.KeyId);
            var data = await bridge.CallAsync(BotToolCatalog.List, JsonSerializer.SerializeToElement(new { }), TimeSpan.Zero, timeout.Token);
            Assert.Equal(1, data.GetProperty("items").GetArrayLength());
            string args = Cli.ParseCodex(evt, true)!.Value.GetRawText();
            var denied = await registry.ExecuteAsync(BotToolCatalog.Notify, args, registry.Authenticate(read.Secret.Reveal()));
            Assert.Equal(ToolErrorCode.FORBIDDEN, denied.Error!.Code);
            Assert.True(settings.SaveAndApply(settings.Desired with
            {
                Configuration = settings.Desired.Configuration with
                {
                    Modules = new() { TelegramBot = true, WriteEnabled = false }
                }
            }).Success);
            denied = await registry.ExecuteAsync(BotToolCatalog.Notify, args, registry.Authenticate(key.Secret.Reveal()));
            Assert.Equal(ToolErrorCode.FORBIDDEN, denied.Error!.Code);
            Assert.Single(_bot.Sent);
        }
        finally { await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
}
