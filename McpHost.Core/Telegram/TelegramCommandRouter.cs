using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Diagnostics;
using McpHost.Core.Settings;
using static McpHost.Core.Telegram.TelegramBotSender;

namespace McpHost.Core.Telegram;

internal sealed partial class TelegramCommandRouter
{
    private readonly TelegramBotStore _store;
    private readonly Func<TelegramBotSettings> _configuration;
    private readonly TelegramBotSender _sender;
    private readonly BotWebhookQueue _hooks;
    private readonly SecretSanitizer _safe;
    private readonly Func<string> _status;
    private TelegramBotSettings Config => _configuration();
    private static readonly JsonSerializerOptions Json = TelegramBotStore.Json;
    internal TelegramCommandRouter(TelegramBotStore store, Func<TelegramBotSettings> configuration, TelegramBotSender sender,
        BotWebhookQueue hooks, SecretSanitizer safe, Func<string> status)
    {
        _store = store; _configuration = configuration; _sender = sender; _hooks = hooks; _safe = safe; _status = status;
    }

    private static ModuleResult Ok(object value) => ModuleResult.Success(JsonSerializer.SerializeToElement(value, Json));
    private static ModuleResult Missing() => ModuleResult.Failure(ToolErrorCode.NOT_FOUND);
    private static string Time(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(3)).ToString("HH:mm") + " МСК";
    private static string Icon(string kind) => kind switch
    { "done" => "✅", "error" => "❌", "decision" => "❓", "agent_reply" => "💬", "system" => "⚙", _ => "ℹ️" };
    private string? Field(JsonElement input, string name) =>
        input.TryGetProperty(name, out var value) ? _safe.Text(value.GetString()!) : null;
    private static bool Match(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static object State(BotDecision d) => new { d.State, d.ChosenIndex, d.ChosenText, d.FreeText, d.AnsweredAt };

    internal async Task<ModuleResult> ExecuteAsync(string tool, JsonElement args, CancellationToken token)
    {
        if (!BotToolCatalog.Validate(tool, args) || _safe.ContainsKnownSecret(args)) return ModuleResult.InvalidArguments();
        string? Get(string name) => Field(args, name);
        if (tool == BotToolCatalog.Get)
        {
            int wait = args.TryGetProperty("wait_seconds", out var seconds) ? seconds.GetInt32() : 0;
            long until = Environment.TickCount64 + wait * 1000;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var existing = _store.Decision(Get("decision_id")!);
                if (existing == null) return Missing();
                if (existing.State != "open" || Environment.TickCount64 >= until) return Ok(State(existing));
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        try
        {
            return _store.Atomic(() =>
            {
                token.ThrowIfCancellationRequested();
                if (tool == BotToolCatalog.List)
                {
                    var page = _store.History(new(Get("project"), Get("kind"), Get("source"),
                        args.TryGetProperty("since", out var since) ? since.GetDateTimeOffset().ToUnixTimeMilliseconds() : 0),
                        args.TryGetProperty("limit", out var limit) ? limit.GetInt32() : 20, Get("cursor"));
                    return Ok(new
                    {
                        items = page.Rows.Select(n => new
                        {
                            n.Id,
                            n.Kind,
                            n.Project,
                            n.Source,
                            n.Title,
                            short_text = Short(n.Text, 80),
                            n.CreatedAt,
                            n.DecisionState
                        }),
                        page.NextCursor
                    });
                }
                if (tool == BotToolCatalog.History)
                {
                    var n = _store.Find(args.GetProperty("notification_id").GetInt64());
                    return n == null ? Missing() : Ok(new
                    {
                        n.Id,
                        n.Kind,
                        n.Project,
                        n.Source,
                        n.Title,
                        n.Text,
                        n.ThreadId,
                        n.TurnId,
                        n.CreatedAt,
                        n.DeliveryState,
                        telegram_message_ids = JsonSerializer.Deserialize<long[]>(n.TelegramMessageIds),
                        decision = n.DecisionId == null ? null : _store.Decision(n.DecisionId)
                    });
                }
                if (tool == BotToolCatalog.Cancel)
                {
                    var d = _store.Decision(Get("decision_id")!);
                    if (d == null) return Missing();
                    if (d.State == "open") Close(d, d.Expires <= _store.Ms ? "expired" : "cancelled");
                    return Ok(new { state = _store.Decision(d.Id)!.State });
                }
                var key = args.GetProperty("dedupe_key").GetString()!;
                if (_store.Dedupe(key) is { } old)
                    return tool == BotToolCatalog.Ask ? old.DecisionId == null ? ModuleResult.InvalidArguments() : Ok(new { old.DecisionId })
                        : Ok(new { notification_id = old.Id, old.DeliveryState });
                var cfg = Config;
                var project = cfg.Projects.FirstOrDefault(p => Match(p.Name, Get("project"))) ?? cfg.FindProjectByCwd(Get("cwd"));
                var projectName = project?.Name ?? "другой проект";
                var source = Get("source") ?? "";
                var thread = Get("thread_id") ?? "";
                if (tool == BotToolCatalog.Ask)
                {
                    var question = Get("question")!;
                    var options = args.GetProperty("options").EnumerateArray().Select(o => new BotOption(Field(o, "label")!, Field(o, "details"))).ToArray();
                    bool free = !args.TryGetProperty("allow_free_text", out var value) || value.GetBoolean();
                    var notification = _store.AddNotice("decision", projectName, source, thread, "", Short(question, 120), question, key);
                    var id = Guid.NewGuid().ToString("N");
                    _store.Exec("""
                        INSERT INTO decisions(id,bot,notification_id,question,options,allow_free,state,chat_id,expires)
                        VALUES($0,$b,$1,$2,$3,$4,'open',$5,$6)
                        """, id, notification, question, JsonSerializer.Serialize(options), free, cfg.NotifyChatId, _store.Ms + 3600000L * cfg.DecisionTtlHours);
                    var buttons = options.Select((o, i) => new[] { new BotButton(o.Label, $"d:{id}:{i}") }).ToList();
                    if (free) buttons.Add([new("✍️ Свой вариант", "d:" + id + ":f")]);
                    var body = question + "\n" + string.Join("\n", options.Select((o, i) => $"{i + 1}. {o.Label}" +
                        (string.IsNullOrWhiteSpace(o.Details) ? "" : " — " + o.Details)));
                    _sender.Text(cfg.NotifyChatId, body, $"❓ {projectName} · {source} — нужен выбор", notification, buttons.ToArray(), full: true);
                    return Ok(new { decision_id = id });
                }
                string text = Get("text")!;
                if (tool == BotToolCatalog.Reply)
                {
                    var name = Get("agent");
                    var agents = cfg.Agents.Where(a => a.Enabled && (Match(a.Id, name) || Match(a.Name, name))).ToArray();
                    if (agents.Length != 1) return ModuleResult.Failure(ToolErrorCode.INVALID_ARGUMENT);
                    var agent = agents[0];
                    long? reply = null;
                    if (args.TryGetProperty("reply_to_notification_id", out var parent))
                    {
                        if (_store.Find(parent.GetInt64()) is not { } n) return Missing();
                        reply = JsonSerializer.Deserialize<long[]>(n.TelegramMessageIds)?.FirstOrDefault();
                        if (reply == 0) reply = null;
                        projectName = n.Project;
                    }
                    long saved = _store.AddNotice("agent_reply", projectName, agent.Name, "", "", Short(text, 120), text, key, agent: agent.Id);
                    _sender.Text(cfg.NotifyChatId, text, "💬 " + agent.Name, saved, reply: reply);
                    return Ok(new { notification_id = saved, delivery_state = "pending" });
                }
                return Notify(key, Get("kind")!, projectName, source, thread, Get("turn_id") ?? "", Get("title")!, text);
            });
        }
        catch (ArgumentException) { return ModuleResult.InvalidArguments(); }
        catch (UnauthorizedAccessException) { return ModuleResult.Failure(ToolErrorCode.FORBIDDEN); }
    }

    private ModuleResult Notify(string key, string kind, string project, string source, string thread, string turn, string title, string text)
    {
        bool muted = kind is "done" or "info" && _store.Get("mute") != null;
        string state = muted ? "muted" : "pending";
        var id = _store.AddNotice(kind, project, source, thread, turn, title, text, key, state);
        if (!muted) _sender.Text(Config.NotifyChatId, title + "\n" + Short(text, 1500),
            $"{Icon(kind)} {project} · {source} · {Time(_store.Now)}", id);
        return Ok(new { notification_id = id, delivery_state = state });
    }

    internal void Report(string text) => Notify(Guid.NewGuid().ToString("D"), "system", "McpHost", "mcphost", "", "",
        "Ошибка доставки", _safe.Text(text));

    internal void Expire() => _store.Atomic(() =>
    {
        foreach (var id in _store.Read("SELECT id FROM decisions WHERE bot=$b AND state='open' AND expires<=$0",
            r => r.GetString(0), _store.Ms)) Close(_store.Decision(id)!, "expired");
        return true;
    });

    private void Close(BotDecision d, string state, int? chosen = null, string? free = null)
    {
        if (state == "answered" && d.Expires <= _store.Ms) state = "expired";
        bool answered = state == "answered";
        var label = answered && chosen.HasValue ? d.Options[chosen.Value].Label : null;
        if (_store.Exec("""
            UPDATE decisions SET state=$0,chosen_index=$1,chosen_text=$2,free_text=$3,answered_at=$4,forwarded_state=$5
            WHERE bot=$b AND id=$6 AND state='open'
            """, state, answered ? chosen : null, label, answered ? free : null, answered ? _store.Ms : null, answered ? "pending" : "none", d.Id) == 0) return;
        _store.Exec("DELETE FROM kv WHERE bot=$b AND name LIKE 'free:%' AND value=$0", d.Id);
        if (d.MessageId.HasValue && Allowed(Config, d.ChatId))
        {
            var result = answered ? "Выбрано: " + (label ?? free) : state == "expired" ? "Срок ответа истёк" : "Вопрос отменён";
            _sender.Queue(new("edit", d.ChatId, Escape(Short(d.Question, 510) + "\n" + Short(result, 300)), Message: d.MessageId));
        }
        else if (!d.MessageId.HasValue)
        {
            _store.Exec("DELETE FROM outbox WHERE bot=$b AND notice=$0 AND state='pending'", d.NotificationId);
            _store.Exec("UPDATE notifications SET delivery_state=$0 WHERE bot=$b AND id=$1", state, d.NotificationId);
        }
        if (answered)
        {
            if (Config.Agent(Config.DecisionHandlerAgentId) is { } handler)
                _hooks.Enqueue(handler, label ?? free ?? "", answer: _store.Decision(d.Id));
            else
            {
                _store.Exec("UPDATE decisions SET forwarded_state='failed' WHERE bot=$b AND id=$0", d.Id);
                Report("Обработчик решений выключен.");
            }
        }
    }
}
