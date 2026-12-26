using System.Text.Json;
using McpHost.Core.Settings;
using static McpHost.Core.Telegram.TelegramBotSender;

namespace McpHost.Core.Telegram;

internal sealed partial class TelegramCommandRouter
{
    internal static bool Authorized(TelegramBotSettings c, TelegramBotIncomingMessage m) =>
        m.SenderId is > 0 && c.OwnerUserIds.Contains(m.SenderId.Value) && !c.GuestUserIds.Contains(m.SenderId.Value)
        && c.EffectiveCommandChatIds.Contains(m.ChatId);

    private const string Help = """
        /status — состояние и очереди
        /history 5 example — последние записи проекта
        /history decisions — вопросы и ответы
        /talk — выбрать агента
        /talk helper текст — написать один раз
        /talk reset — вернуть собеседника по умолчанию
        /who — текущий собеседник
        /mute 30 или /mute off — тихий режим
        /cancel — отменить ввод своего ответа
        /help — эта справка
        """;
    private static string Free(TelegramBotIncomingMessage m) => $"free:{m.ChatId}:{m.SenderId}";
    private static string Current(TelegramBotIncomingMessage m) => $"agent:{m.ChatId}:{m.SenderId}";
    private TelegramBotAgent? Active(TelegramBotIncomingMessage m) => Config.Agent(_store.Get(Current(m)) ?? Config.DefaultTalkTarget);

    internal void Route(TelegramBotIncomingMessage m)
    {
        if (!Authorized(Config, m) || m.Text == null) return;
        if (m.CallbackId != null)
        {
            var accepted = Callback(m);
            _sender.Queue(new("ack", m.ChatId, accepted ? "Принято" : "Кнопка недействительна", Callback: m.CallbackId));
            return;
        }
        var text = _safe.Text(m.Text.Trim());
        var words = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return;
        string command = words[0].Split('@')[0].ToLowerInvariant();
        string args = words.Length > 1 ? words[1].Trim() : "";
        void Say(string s) => _sender.Text(m.ChatId, s);
        if (command == "/cancel")
        {
            _store.Set(Free(m), null);
            Say("Ввод своего ответа отменён.");
            return;
        }
        if (_store.Get(Free(m)) is string pending)
        {
            _store.Set(Free(m), null);
            var d = _store.Decision(pending);
            if (d is { State: "open", AllowFreeText: true } && d.Expires > _store.Ms && d.ChatId == m.ChatId)
            { Close(d, "answered", free: text); Say("Ответ принят."); }
            else Say("Этот вопрос уже закрыт.");
            return;
        }
        switch (command)
        {
            case "/start": Say("Вы подключены к McpHost. Напишите агенту или выберите его через /talk. Все команды — /help."); break;
            case "/help": Say(Help); break;
            case "/status":
                var latest = _store.Read("""
                    SELECT project,kind,created_at FROM notifications WHERE bot=$b AND id IN
                    (SELECT max(id) FROM notifications WHERE bot=$b GROUP BY project) ORDER BY id DESC
                    """, r => $"{r.GetString(0)} · {r.GetString(1)} · {Time(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)))}");
                var failed = _store.Number("SELECT COUNT(*) FROM outbox WHERE bot=$b AND state IN ('failed','outcome_unknown')");
                var open = _store.Number("SELECT COUNT(*) FROM decisions WHERE bot=$b AND state='open'");
                Say($"{_status()}\nВ очереди: {_store.QueueDepth} · Ошибок: {failed}\nОткрытых вопросов: {open}\n" +
                    $"Собеседник: {Active(m)?.Name ?? "не выбран"}\nТихий режим: {_store.Get("mute") ?? "выкл."}\n" + string.Join("\n", latest));
                break;
            case "/mute":
                if (args == "off") { _store.Set("mute", null); Say("Уведомления включены."); break; }
                int minutes = 60;
                if (args != "" && (!int.TryParse(args, out minutes) || minutes < 1))
                { Say("Используйте /mute 30 или /mute off."); break; }
                var until = _store.Now.AddMinutes(minutes);
                _store.Set("mute", Time(until), until.ToUnixTimeMilliseconds());
                Say($"Тихий режим до {Time(until)}. Вопросы, ошибки и ответы агентов придут сразу.");
                break;
            case "/history": History(m, args); break;
            case "/talk": Talk(m, args); break;
            case "/who": Say("Собеседник: " + (Active(m)?.Name ?? "не выбран")); break;
            default:
                if (text.StartsWith('/')) { Say("Неизвестная команда. См. /help"); break; }
                var recipient = Active(m);
                long? parent = null;
                if (m.ReplyTo.HasValue && long.TryParse(_store.Get($"reply:{m.ChatId}:{m.ReplyTo}"), out var id) &&
                    _store.Find(id) is { AgentId: not null } prior)
                { recipient = Config.Agent(prior.AgentId); parent = id; }
                Forward(m, recipient, text, parent);
                break;
        }
    }

    private void Forward(TelegramBotIncomingMessage m, TelegramBotAgent? agent, string text, long? parent = null)
    {
        if (agent == null) { _sender.Text(m.ChatId, "Выберите доступного агента через /talk."); return; }
        _hooks.Enqueue(agent, text, parent);
        _sender.Text(m.ChatId, "→ " + agent.Name);
    }

    private void Talk(TelegramBotIncomingMessage m, string args)
    {
        if (Match(args, "reset"))
        {
            _store.Set(Current(m), null);
            _sender.Text(m.ChatId, "Собеседник: " + (Active(m)?.Name ?? "не выбран"));
            return;
        }
        var enabled = Config.Agents.Where(a => a.Enabled).ToArray();
        var matches = enabled;
        string message = "";
        if (args != "")
        {
            var exact = enabled.SelectMany(a => a.Aliases.Append(a.Id).Append(a.Name).Select(alias => (Agent: a, Alias: alias)))
                .Where(x => Match(x.Alias, args) || args.StartsWith(x.Alias + " ", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Alias.Length).ToArray();
            int length = exact.FirstOrDefault().Alias?.Length ?? 0;
            if (length > 0) matches = exact.Where(x => x.Alias.Length == length).Select(x => x.Agent).Distinct().ToArray();
            else
            {
                length = args.Split(' ')[0].Length;
                matches = enabled.Where(a => a.Name.StartsWith(args[..length], StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            message = args[length..].Trim();
            if (matches.Length == 1)
            {
                if (message != "") Forward(m, matches[0], message);
                else Choose(m, matches[0]);
                return;
            }
        }
        if (matches.Length == 0) { _sender.Text(m.ChatId, "Агент не найден. См. /talk"); return; }
        var list = string.Join("\n", matches.Select(a => (Active(m)?.Id == a.Id ? "✓ " : "") + a.Name + " · " + string.Join(", ", a.Aliases)));
        var data = new Menu(m.SenderId!.Value, matches.Select(a => a.Id).ToArray(), message, null, null, 0, []);
        ShowMenu(m, list, data, matches.Select((a, i) => new BotButton(Short(a.Name, 40), "a" + i)).ToList());
    }
    private void Choose(TelegramBotIncomingMessage m, TelegramBotAgent a)
    {
        _store.Set(Current(m), a.Id);
        _sender.Text(m.ChatId, "Собеседник: " + a.Name);
    }

    private const string HistoryHelp = "Примеры: /history 5 example, /history decisions, /history #12.";
    private void History(TelegramBotIncomingMessage m, string args)
    {
        if (args.StartsWith('#') && long.TryParse(args[1..], out var id)) { Full(m, id); return; }
        int? limit = null;
        string? project = null, kind = null;
        foreach (string word in args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(word, out int n) && limit == null && n is >= 1 and <= 50) { limit = n; continue; }
            if (Match(word, "decisions") && kind == null) { kind = "decision"; continue; }
            var found = Config.Projects.Where(p => p.Name.StartsWith(word, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length != 1 || project != null) { _sender.Text(m.ChatId, HistoryHelp); return; }
            project = found[0].Name;
        }
        Page(m, new(project, kind), limit ?? 10, null, null);
    }
    private sealed record Menu(long Owner, string[] Agents, string Message, BotFilter? Filter, string? Next, int Limit, long[] Rows,
        string? Previous = null);
    private void Page(TelegramBotIncomingMessage m, BotFilter filter, int limit, string? cursor, string? previous)
    {
        var page = _store.History(filter, limit, cursor);
        var menu = new Menu(m.SenderId!.Value, [], "", filter, page.NextCursor, limit, page.Rows.Select(n => n.Id).ToArray(), previous);
        HistoryMenu(m, menu);
    }
    private void HistoryMenu(TelegramBotIncomingMessage m, Menu menu)
    {
        var rows = menu.Rows.Select(_store.Find).OfType<BotNotice>().ToArray();
        if (rows.Length == 0) { _sender.Text(m.ChatId, "Записей нет."); return; }
        var text = string.Join("\n", rows.Select(n => $"#{n.Id} {Time(n.CreatedAt)} {Icon(n.Kind)} {n.Project} · {n.Source} " +
            (n.DecisionState == null ? "" : n.DecisionState + " ") + Short(n.Title + " " + n.Text, 80).Replace('\n', ' ')));
        var buttons = rows.Select(n => new BotButton("#" + n.Id, "r" + n.Id)).ToList();
        if (menu.Next != null) buttons.Add(new("◀ Раньше", "older"));
        if (menu.Previous != null) buttons.Add(new("Позже ▶", "newer"));
        ShowMenu(m, text, menu, buttons);
    }
    private void Full(TelegramBotIncomingMessage m, long id)
    {
        if (_store.Find(id) is not { } n) { _sender.Text(m.ChatId, "Запись не найдена."); return; }
        var d = n.DecisionId == null ? null : _store.Decision(n.DecisionId);
        string extra = d == null ? "" : "\n" + string.Join("\n", d.Options.Select(o => o.Label + " " + o.Details)) + "\n" + d.State + " " + (d.ChosenText ?? d.FreeText);
        _sender.Text(m.ChatId, n.Title + "\n" + n.Text + extra, $"#{id} · {n.Project} · {n.Source}", full: true);
    }
    private void ShowMenu(TelegramBotIncomingMessage m, string text, Menu menu, List<BotButton> buttons)
    {
        var id = Guid.NewGuid().ToString("N");
        _store.Set("menu:" + id, JsonSerializer.Serialize(menu), _store.Ms + 3600000);
        var keyboard = buttons.Select(b => b with { Data = $"m:{id}:{b.Data}" }).Chunk(menu.Filter == null ? 1 : 4).ToArray();
        _sender.Text(m.ChatId, text, buttons: keyboard, binding: id, full: true);
    }

    private bool Callback(TelegramBotIncomingMessage m)
    {
        var data = m.Text!.Split(':');
        if (data.Length != 3 || !Guid.TryParseExact(data[1], "N", out _) ||
            System.Text.Encoding.UTF8.GetByteCount(m.Text) > 64 || m.MessageId <= 0) return false;
        var id = data[1]; var action = data[2];
        if (data[0] == "d")
        {
            var d = _store.Decision(id);
            if (d is not { State: "open" } || d.ChatId != m.ChatId || d.MessageId != m.MessageId || d.Expires <= _store.Ms) return false;
            if (action == "f" && d.AllowFreeText)
            {
                _store.Set(Free(m), id, Math.Min(d.Expires, _store.Ms + 600000));
                _sender.Text(m.ChatId, "Напишите свой ответ в течение 10 минут. Отмена — /cancel.");
                return true;
            }
            if (action.Length != 1 || !char.IsAsciiDigit(action[0]) || action[0] - '0' >= d.Options.Length) return false;
            Close(d, "answered", action[0] - '0');
            return true;
        }
        if (data[0] != "m" || _store.Get("binding:" + id) != $"{m.ChatId}:{m.MessageId}" ||
            _store.Get("menu:" + id) is not string stored || JsonSerializer.Deserialize<Menu>(stored) is not { } menu ||
            menu.Owner != m.SenderId) return false;
        if (menu.Filter == null)
        {
            if (!action.StartsWith('a') || !int.TryParse(action[1..], out var i) || i < 0 || i >= menu.Agents.Length ||
                Config.Agent(menu.Agents[i]) is not { } target) return false;
            if (menu.Message != "") Forward(m, target, menu.Message); else Choose(m, target);
            _store.Set("menu:" + id, null);
        }
        else if (action == "older" && menu.Next != null) Page(m, menu.Filter, menu.Limit, menu.Next, id);
        else if (action == "newer" && menu.Previous != null && _store.Get("menu:" + menu.Previous) is string prior)
            HistoryMenu(m, JsonSerializer.Deserialize<Menu>(prior)!);
        else if (action.StartsWith('r') && long.TryParse(action[1..], out long n) && menu.Rows.Contains(n)) Full(m, n);
        else return false;
        return true;
    }
}
