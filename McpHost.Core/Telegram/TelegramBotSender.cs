using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;
using Telegram.Bot.Types;

namespace McpHost.Core.Telegram;

internal sealed class TelegramBotSender(TelegramBotStore store, Func<TelegramBotSettings> config,
    ITelegramBotConnection connection, TelegramApiGate gate)
{
    internal static readonly BotCommand[] Commands =
    [
        new() { Command="start", Description="Начать работу" },
        new() { Command="help", Description="Команды и примеры" },
        new() { Command="status", Description="Состояние и очереди" },
        new() { Command="history", Description="Уведомления и решения" },
        new() { Command="talk", Description="Выбрать собеседника" },
        new() { Command="who", Description="Текущий собеседник" },
        new() { Command="mute", Description="Приостановить уведомления" },
        new() { Command="cancel", Description="Отменить ввод своего варианта" }
    ];

    internal static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    internal static string Short(string text, int max)
    {
        if (text.Length <= max) return text;
        int end = max - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }
    // Only this formatter emits markup. Split on plain-text boundaries before escaping.
    internal static IEnumerable<string> Parts(string text, string? label = null, bool full = false)
    {
        const string suffix = "\n…полный текст: /history";
        string header = label == null ? "" : "<b>" + Escape(Short(label, 180)) + "</b>\n";
        int start = 0;
        for (int i = 0; start < text.Length || i == 0; i++)
        {
            int length = header.Length, end = start, paragraph = -1;
            bool last = !full && i == 3;
            int max = last && (text.Length - start > 4096 || Escape(text[start..]).Length > 4096) ? 4096 - suffix.Length : 4096;
            while (end < text.Length)
            {
                var c = text[end];
                int size = c switch { '&' => 5, '<' or '>' => 4, _ => 1 };
                if (length + size > max) break;
                length += size;
                if (c == '\n') paragraph = end + 1;
                end++;
            }
            if (end < text.Length && end > start && char.IsHighSurrogate(text[end - 1])) end--;
            if (!last && end < text.Length && paragraph > start + (end - start) / 2) end = paragraph;
            yield return header + Escape(text[start..end]) + (last && end < text.Length ? suffix : "");
            if (last) yield break;
            start = end;
            header = "";
        }
    }
    internal static bool Allowed(TelegramBotSettings c, long chat) =>
        chat != 0 && (chat == c.NotifyChatId || c.EffectiveCommandChatIds.Contains(chat));
    internal void Queue(BotPost post, long? notice = null)
    {
        if (!Allowed(config(), post.Chat)) throw new UnauthorizedAccessException("FORBIDDEN");
        store.Enqueue("telegram", post.Chat.ToString(), JsonSerializer.Serialize(post), notice);
    }

    internal void Text(long chat, string text, string? label = null, long? notice = null, BotButton[][]? buttons = null,
        long? reply = null, string? binding = null, bool full = false)
    {
        var parts = Parts(text, label, full).ToArray();
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            Queue(new("send", chat, parts[i], last ? buttons : null, ReplyTo: i == 0 ? reply : null, Binding: last ? binding : null), notice);
        }
    }

    private readonly Queue<long> _sent = new(JsonSerializer.Deserialize<long[]>(store.Get("telegram.sent") ?? "[]")!);
    private long _resume;
    internal async Task<bool> RunOnceAsync(CancellationToken token)
    {
        var now = store.Ms;
        while (_sent.TryPeek(out long at) && at <= now - 60000) _sent.Dequeue();
        if (_sent.Count >= config().RateLimitPerMinute || now < _resume || store.Get("telegram.retry") != null) return false;
        var job = store.Take("telegram");
        if (job == null) return false;
        var post = JsonSerializer.Deserialize<BotPost>(job.Payload)!;
        if (!Allowed(config(), post.Chat)) { store.Complete(job, "FORBIDDEN"); return true; }
        bool started = false;
        var result = await gate.ExecuteAsync(async ct =>
        {
            if (!Allowed(config(), post.Chat)) throw new TelegramPeerUnavailableException();
            started = true;
            switch (post.Action)
            {
                case "send": return await connection.SendMessageAsync(post, ct);
                case "edit": await connection.EditMessageTextAsync(post, ct); break;
                case "markup": await connection.EditMessageReplyMarkupAsync(post, ct); break;
                case "ack": await connection.AnswerCallbackQueryAsync(post, ct); break;
                case "commands": await connection.SetMyCommandsAsync(Commands, ct); break;
                default: throw new InvalidDataException();
            }
            return 0;
        }, token);
        if (started && post.Action == "send" && result.Error is not (TelegramApiError.FloodWait or TelegramApiError.NotSent))
        {
            _sent.Enqueue(now);
            store.Set("telegram.sent", JsonSerializer.Serialize(_sent.ToArray()), now + 60000);
        }
        if (result.IsSuccess)
        {
            store.Atomic(() =>
            {
                if (result.Value > 0)
                {
                    if (post.Binding != null) store.Set("binding:" + post.Binding, post.Chat + ":" + result.Value, store.Ms + 3600000);
                    if (job.Notice is long id)
                    {
                        store.Exec("UPDATE notifications SET telegram_message_ids=json_insert(telegram_message_ids,'$[#]',$0) WHERE bot=$b AND id=$1", result.Value, id);
                        store.Set("reply:" + post.Chat + ":" + result.Value, id.ToString(), store.Ms + 86400000L * config().HistoryRetentionDays);
                        if (post.Buttons != null)
                            store.Exec("UPDATE decisions SET message_id=$0 WHERE bot=$b AND notification_id=$1", result.Value, id);
                    }
                }
                if (post.Buttons != null && job.Notice is long notice && store.Find(notice)?.DecisionState is "expired" or "cancelled")
                    Queue(new("markup", post.Chat, "", Message: result.Value));
                return store.Complete(job, null);
            });
        }
        else if (result.Error == TelegramApiError.FloodWait)
        {
            int delay = Math.Max(1, result.RetryAfterSeconds ?? 30);
            _resume = store.Ms + delay * 1000L;
            store.Set("telegram.retry", _resume.ToString(), _resume);
            store.Complete(job, "RATE_LIMITED", true, delay);
        }
        else if (result.Error is TelegramApiError.SessionRevoked or TelegramApiError.PeerUnavailable)
            store.Complete(job, "FORBIDDEN");
        else if (post.Action == "send" && started && result.Error != TelegramApiError.NotSent)
            store.Complete(job, "OUTCOME_UNKNOWN");
        else store.Complete(job, "NETWORK", true);
        return true;
    }
}
