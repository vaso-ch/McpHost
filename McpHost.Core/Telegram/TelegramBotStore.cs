using Microsoft.Data.Sqlite;
using McpHost.Core.Settings;
using System.Globalization;
using System.Text.Json;

namespace McpHost.Core.Telegram;

internal sealed record BotNotice(long Id, string Kind, string Project, string Source, string ThreadId, string TurnId,
    string Title, string Text, DateTimeOffset CreatedAt, string DeliveryState, string? DecisionState,
    string? DecisionId, string? AgentId, string TelegramMessageIds);
internal sealed record BotHistory(BotNotice[] Rows, string? NextCursor);
internal sealed record BotFilter(string? Project = null, string? Kind = null, string? Source = null, long Since = 0);
internal sealed record BotJob(long Id, string Channel, string Target, string Payload, int Attempts, long? Notice, string? Decision);
internal sealed record BotOption(string Label, string? Details = null);
internal sealed record BotDecision(string Id, long NotificationId, string Question, BotOption[] Options, bool AllowFreeText,
    string State, int? ChosenIndex, string? ChosenText, string? FreeText, DateTimeOffset? AnsweredAt,
    string ForwardedState, long ChatId, long? MessageId, long Expires);

// One connection per active bot. All local mutations for a command share the same transaction.
// No network operation or asynchronous wait runs under this lock.
public sealed class TelegramBotStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _sync = new();
    private readonly string _scope;
    private SqliteTransaction? _tx;
    private readonly TimeProvider _clock;
    internal DateTimeOffset Now => _clock.GetUtcNow();
    internal long Ms => Now.ToUnixTimeMilliseconds();
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public TelegramBotStore(string root, string scope, TimeProvider? clock = null)
    {
        _scope = scope;
        _clock = clock ?? TimeProvider.System;
        var folder = Path.Combine(Path.GetFullPath(root), "telegram-bot");
        StorePermissions.PrepareDirectory(folder);
        var permanent = Path.Combine(folder, "permanent");
        StorePermissions.PrepareDirectory(permanent);
        var file = Path.Combine(permanent, "telegram-bot.db");
        foreach (var ext in new[] { "", "-wal", "-shm", "-journal" }) StorePermissions.RejectLink(file + ext);
        _db = new(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 3 }.ToString());
        try
        {
            _db.Open();
            StorePermissions.ProtectFile(file);
            Exec("PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;");
            Atomic(() =>
            {
                var version = Number("PRAGMA user_version");
                if (version > 1) throw new InvalidDataException("Unsupported Telegram database version.");
                if (version == 0) Exec("""
                    CREATE TABLE notifications(
                      id INTEGER PRIMARY KEY AUTOINCREMENT, bot TEXT NOT NULL, kind TEXT, project TEXT, source TEXT,
                      thread_id TEXT, turn_id TEXT, title TEXT, text TEXT, created_at INTEGER, telegram_message_ids TEXT DEFAULT '[]',
                      delivery_state TEXT, dedupe_key TEXT NOT NULL, agent_id TEXT, UNIQUE(bot,dedupe_key));
                    CREATE INDEX history ON notifications(bot,id DESC);
                    CREATE TABLE decisions(
                      id TEXT PRIMARY KEY, bot TEXT, notification_id INTEGER UNIQUE, question TEXT, options TEXT, allow_free INTEGER,
                      state TEXT, chosen_index INTEGER, chosen_text TEXT, free_text TEXT, answered_at INTEGER,
                      forwarded_state TEXT DEFAULT 'none', chat_id INTEGER, message_id INTEGER, expires INTEGER);
                    CREATE TABLE inbound(
                      bot TEXT, update_id INTEGER, kind TEXT, chat_id INTEGER, sender_id INTEGER, text TEXT,
                      received_at INTEGER, processing_state TEXT, attempts INTEGER DEFAULT 0, data TEXT, PRIMARY KEY(bot,update_id));
                    CREATE TABLE outbox(
                      id INTEGER PRIMARY KEY AUTOINCREMENT, bot TEXT, channel TEXT, target TEXT, payload TEXT, attempts INTEGER DEFAULT 0,
                      next_attempt_at INTEGER, state TEXT, last_error_code TEXT, notice INTEGER, decision TEXT, created INTEGER);
                    CREATE INDEX pending ON outbox(bot,channel,state,next_attempt_at);
                    CREATE TABLE kv(bot TEXT, name TEXT, value TEXT, until_ms INTEGER, PRIMARY KEY(bot,name));
                    PRAGMA user_version=1;
                    """);
                Exec("UPDATE outbox SET state=CASE channel WHEN 'telegram' THEN 'outcome_unknown' ELSE 'pending' END WHERE bot=$b AND state='sending'");
                // Do not deliver the tail of a split message when the head might already have been sent.
                Exec("""
                    UPDATE outbox SET state='failed',last_error_code='OUTCOME_UNKNOWN' WHERE bot=$b AND state='pending'
                    AND notice IN (SELECT notice FROM outbox WHERE bot=$b AND state='outcome_unknown')
                    """);
                Exec("UPDATE notifications SET delivery_state='outcome_unknown' WHERE bot=$b AND id IN (SELECT notice FROM outbox WHERE bot=$b AND state='outcome_unknown')");
                return true;
            });
        }
        catch { _db.Dispose(); throw; }
    }

    internal T Atomic<T>(Func<T> action)
    {
        lock (_sync)
        {
            if (_tx != null) return action();
            using var transaction = _db.BeginTransaction();
            _tx = transaction;
            try { var value = action(); transaction.Commit(); return value; }
            finally { _tx = null; }
        }
    }

    private SqliteCommand Command(string sql, object?[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        if (sql.Contains("$b", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$b", _scope);
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return cmd;
    }
    internal int Exec(string sql, params object?[] args)
    { lock (_sync) { using var cmd = Command(sql, args); return cmd.ExecuteNonQuery(); } }
    internal long Number(string sql, params object?[] args)
    { lock (_sync) { using var cmd = Command(sql, args); return cmd.ExecuteScalar() is long n ? n : 0; } }
    internal List<T> Read<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        lock (_sync)
        {
            using var cmd = Command(sql, args);
            using var rows = cmd.ExecuteReader();
            List<T> result = [];
            while (rows.Read()) result.Add(map(rows));
            return result;
        }
    }
    public void Dispose() { lock (_sync) _db.Dispose(); }
    internal string? Get(string key) => Read("SELECT value FROM kv WHERE bot=$b AND name=$0 AND (until_ms IS NULL OR until_ms>$1)",
        r => r.GetString(0), key, Ms).FirstOrDefault();
    internal void Set(string key, string? value, long? until = null)
    {
        if (value == null) Exec("DELETE FROM kv WHERE bot=$b AND name=$0", key);
        else Exec("INSERT OR REPLACE INTO kv VALUES($b,$0,$1,$2)", key, value, until);
    }
    internal long Offset => long.TryParse(Get("offset"), out long n) ? n : 0;
    internal void Accept(long id, TelegramBotIncomingMessage? message) => Atomic(() =>
    {
        if (id <= Offset) return false;
        var kind = message == null ? "ignored" : message.CallbackId != null ? "callback" :
            message.Text?.StartsWith('/') == true ? "command" : "message";
        Exec("""
            INSERT OR IGNORE INTO inbound(bot,update_id,kind,chat_id,sender_id,text,received_at,processing_state,data)
            VALUES($b,$0,$1,$2,$3,$4,$5,$6,$7)
            """, id, kind, message?.ChatId, message?.SenderId, message?.Text, Ms,
            message == null ? "ignored" : "pending", message == null ? null : JsonSerializer.Serialize(message));
        Set("offset", id.ToString(CultureInfo.InvariantCulture));
        return true;
    });
    internal bool ProcessNext(Action<TelegramBotIncomingMessage> handle)
    {
        var next = Read("SELECT update_id,data FROM inbound WHERE bot=$b AND processing_state='pending' ORDER BY update_id LIMIT 1",
            r => (Id: r.GetInt64(0), Data: r.GetString(1))).FirstOrDefault();
        if (next.Data == null) return false;
        try
        {
            return Atomic(() =>
            {
                if (Exec("UPDATE inbound SET processing_state='processed',attempts=attempts+1 WHERE bot=$b AND update_id=$0 AND processing_state='pending'", next.Id) == 0) return false;
                handle(JsonSerializer.Deserialize<TelegramBotIncomingMessage>(next.Data)!);
                return true;
            });
        }
        catch
        {
            Exec("UPDATE inbound SET attempts=attempts+1, processing_state=CASE WHEN attempts>=4 THEN 'failed' ELSE 'pending' END WHERE bot=$b AND update_id=$0", next.Id);
            throw;
        }
    }
    internal long AddNotice(string kind, string project, string source, string thread, string turn, string title, string text,
        string dedupe, string state = "pending", string? agent = null)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) > 65536) throw new ArgumentException("Message too large.");
        return Number("""
            INSERT INTO notifications(bot,kind,project,source,thread_id,turn_id,title,text,created_at,dedupe_key,delivery_state,agent_id)
            VALUES($b,$0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            ON CONFLICT(bot,dedupe_key) DO NOTHING RETURNING id
            """, kind, project, source, thread, turn, title, text, Ms, dedupe, state, agent);
    }

    private const string Notices = """
        SELECT n.id,n.kind,n.project,n.source,n.thread_id,n.turn_id,n.title,n.text,n.created_at,n.delivery_state,
               d.state,d.id,n.agent_id,n.telegram_message_ids
        FROM notifications n LEFT JOIN decisions d ON d.notification_id=n.id AND d.bot=n.bot WHERE n.bot=$b
        """;
    private static string? Optional(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static BotNotice Notice(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)), r.GetString(9), Optional(r, 10), Optional(r, 11),
        Optional(r, 12), r.GetString(13));
    internal BotNotice? Find(long id) => Read(Notices + " AND n.id=$0", Notice, id).FirstOrDefault();
    internal BotNotice? Dedupe(string key) => Read(Notices + " AND n.dedupe_key=$0", Notice, key).FirstOrDefault();
    private sealed record Page(BotFilter Filter, long Before);
    internal BotHistory History(BotFilter filter, int limit, string? cursor = null)
    {
        if (limit is < 1 or > 100) throw new ArgumentException();
        var before = long.MaxValue;
        if (cursor != null)
        {
            var page = JsonSerializer.Deserialize<Page>(Get("page:" + cursor) ?? throw new ArgumentException())!;
            if (page.Filter != filter && filter != new BotFilter()) throw new ArgumentException();
            filter = page.Filter;
            before = page.Before;
        }
        var list = Read(Notices + """

            AND n.id<$0 AND ($1 IS NULL OR n.project=$1 COLLATE NOCASE)
            AND ($2 IS NULL OR n.kind=$2) AND ($3 IS NULL OR n.source=$3)
            AND n.created_at>=$4 ORDER BY n.id DESC LIMIT $5
            """, Notice, before, filter.Project, filter.Kind, filter.Source, filter.Since, limit + 1);
        string? next = null;
        if (list.Count > limit)
        {
            list.RemoveAt(limit);
            next = Guid.NewGuid().ToString("N");
            Set("page:" + next, JsonSerializer.Serialize(new Page(filter, list[^1].Id)), Ms + 3600000);
        }
        return new(list.ToArray(), next);
    }
    internal BotDecision? Decision(string id) => Read("""
        SELECT id, notification_id,question,options,allow_free,state,chosen_index,chosen_text,free_text,answered_at,
          forwarded_state,chat_id,message_id,expires FROM decisions WHERE bot=$b AND id=$0
        """, r => new BotDecision(r.GetString(0), r.GetInt64(1), r.GetString(2), JsonSerializer.Deserialize<BotOption[]>(r.GetString(3))!,
            r.GetBoolean(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6), Optional(r, 7), Optional(r, 8),
            r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)), r.GetString(10),
            r.GetInt64(11), r.IsDBNull(12) ? null : r.GetInt64(12), r.GetInt64(13)), id).FirstOrDefault();

    internal void Enqueue(string channel, string target, string payload, long? notice = null, string? decision = null) =>
        Exec("""
            INSERT INTO outbox(bot,channel,target,payload,next_attempt_at,state,notice,decision,created)
            VALUES($b,$0,$1,$2,$3,'pending',$4,$5,$3)
            """, channel, target, payload, Ms, notice, decision);
    internal int QueueDepth => (int)Number("SELECT COUNT(*) FROM outbox WHERE bot=$b AND state IN ('pending','sending')");
    internal BotJob? Take(string channel) => Atomic(() =>
    {
        var row = Read("""
            SELECT id,channel,target,payload,attempts,notice,decision FROM outbox o
            WHERE bot=$b AND state='pending' AND channel=$0 AND next_attempt_at<=$1
            AND NOT EXISTS (SELECT 1 FROM outbox p WHERE p.bot=o.bot AND p.channel=o.channel AND p.id<o.id
              AND p.notice=o.notice AND p.state IN ('pending','sending'))
            ORDER BY id LIMIT 1
            """, r => new BotJob(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetInt64(5), Optional(r, 6)), channel, Ms).FirstOrDefault();
        if (row != null) Exec("UPDATE outbox SET state='sending',attempts=attempts+1 WHERE bot=$b AND id=$0", row.Id);
        return row;
    });
    internal string Complete(BotJob job, string? error, bool retry = false, int? delaySeconds = null) => Atomic(() =>
    {
        bool webhook = job.Channel == "agent_webhook";
        var state = error == null ? "sent" : error == "OUTCOME_UNKNOWN" ? "outcome_unknown" :
            retry && (!webhook || job.Attempts < 9) ? "pending" : "failed";
        long delay = Math.Max(delaySeconds ?? 0, Math.Min(webhook ? 1800 : 300, (webhook ? 30 : 2) << Math.Min(job.Attempts, 10)));
        Exec("UPDATE outbox SET state=$0,last_error_code=$1,next_attempt_at=$2 WHERE bot=$b AND id=$3", state, error, Ms + delay * 1000, job.Id);
        if (webhook && job.Decision != null)
            Exec("UPDATE decisions SET forwarded_state=$0 WHERE bot=$b AND id=$1", state, job.Decision);
        if (job.Notice.HasValue && !webhook)
        {
            if (state is "failed" or "outcome_unknown")
                Exec("UPDATE outbox SET state='failed' WHERE bot=$b AND notice=$0 AND state='pending'", job.Notice);
            if (state != "sent" || Number("SELECT COUNT(*) FROM outbox WHERE bot=$b AND notice=$0 AND state!='sent'", job.Notice) == 0)
                Exec("UPDATE notifications SET delivery_state=$0 WHERE bot=$b AND id=$1", state, job.Notice);
        }
        return state;
    });
    internal void Cleanup(int days) => Atomic(() =>
    {
        var cutoff = Ms - days * 86400000L;
        Exec("DELETE FROM kv WHERE bot=$b AND until_ms<=$0", Ms);
        Exec("DELETE FROM inbound WHERE bot=$b AND received_at<$0 AND processing_state!='pending'", cutoff);
        Exec("DELETE FROM outbox WHERE bot=$b AND created<$0 AND state NOT IN ('sending','pending')", cutoff);
        Exec("""
            DELETE FROM notifications WHERE bot=$b AND created_at<$0
              AND id NOT IN (SELECT notification_id FROM decisions WHERE bot=$b AND state='open')
              AND id NOT IN (SELECT notice FROM outbox WHERE bot=$b AND notice IS NOT NULL AND state IN ('pending','sending'))
            """, cutoff);
        Exec("DELETE FROM decisions WHERE bot=$b AND notification_id NOT IN (SELECT id FROM notifications WHERE bot=$b)");
        return true;
    });
}
