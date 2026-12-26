using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;

namespace McpHost.Core.Telegram;

internal static class BotToolCatalog
{
    internal const string Notify = "telegram_bot_notify", Ask = "telegram_bot_ask_decision",
        Get = "telegram_bot_get_decision", Cancel = "telegram_bot_cancel_decision",
        List = "telegram_bot_history_list", History = "telegram_bot_history_get", Reply = "telegram_bot_agent_reply";

    private static readonly Dictionary<string, string> Fields = new()
    {
        [Notify] = "kind source project? cwd? title text thread_id? turn_id? dedupe_key",
        [Ask] = "project source question options allow_free_text? thread_id? dedupe_key",
        [Get] = "decision_id wait_seconds?",
        [Cancel] = "decision_id reason",
        [List] = "project? kind? source? since? cursor? limit?",
        [History] = "notification_id",
        [Reply] = "agent text reply_to_notification_id? dedupe_key"
    };
    internal static readonly ToolDescriptor[] Tools = Fields.Select(pair =>
    {
        string name = pair.Key;
        string[] fields = pair.Value.Split(' ');
        object Property(string field) => field switch
        {
            "limit" => new { type = "integer", minimum = 1, maximum = 100 },
            "wait_seconds" => new { type = "integer", minimum = 0, maximum = 25 },
            "reply_to_notification_id" or "notification_id" => new { type = "integer", minimum = 1 },
            "allow_free_text" => new { type = "boolean" },
            "options" => new
            {
                type = "array",
                minItems = 2,
                maxItems = 8,
                items = new
                {
                    type = "object",
                    required = new[] { "label" },
                    properties = new { label = new { type = "string", minLength = 1, maxLength = 40 }, details = new { type = "string", maxLength = 2000 } },
                    additionalProperties = false
                }
            },
            "kind" when name == Notify => new { type = "string", @enum = new[] { "done", "info", "error" } },
            "since" => new { type = "string", format = "date-time" },
            _ => new { type = "string", maxLength = field switch { "question" => 2000, "text" => 65536, "cwd" => 4096, _ => 512 } }
        };
        var input = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = fields.Select(f => f.TrimEnd('?')).ToDictionary(f => f, Property),
            ["required"] = fields.Where(f => !f.EndsWith('?')).ToArray()
        };
        if (name == Notify) input["oneOf"] = new[] { new { required = new[] { "project" } }, new { required = new[] { "cwd" } } };
        string output = name switch
        {
            Notify or Reply => """{"notification_id":{"type":"integer"},"delivery_state":{"type":"string"}}""",
            Ask => """{"decision_id":{"type":"string"}}""",
            Get => """{"state":{"type":"string"},"chosen_index":{"type":["integer","null"]},"chosen_text":{"type":["string","null"]},"free_text":{"type":["string","null"]},"answered_at":{"type":["string","null"]}}""",
            Cancel => """{"state":{"type":"string"}}""",
            List => """{"items":{"type":"array","items":{"type":"object"}},"next_cursor":{"type":["string","null"]}}""",
            _ => "{}"
        };
        var schema = JsonSerializer.Serialize(new { type = "object", properties = JsonSerializer.Deserialize<JsonElement>(output) });
        return new ToolDescriptor(name, JsonSerializer.Serialize(input), schema, name is Get or History or List ? ToolAccess.Read : ToolAccess.Write,
            name switch
            {
                Notify => "Record and send one notification. Retry using the same dedupe_key.",
                Ask => "Ask the owner a blocking question with 2 to 8 labelled choices.",
                Get => "Read a decision by ID. Wait up to 25 seconds.",
                Cancel => "Cancel an unanswered decision.",
                List => "List recent notifications, newest first, with an opaque cursor.",
                History => "Read a complete notification and its decision.",
                _ => "Reply as a registered Grok agent."
            },
            name == Notify ? "telegram-bot" : null);
    }).ToArray();

    internal static bool Validate(string tool, JsonElement args)
    {
        if (!Fields.TryGetValue(tool, out var spec) || args.ValueKind != JsonValueKind.Object) return false;
        string[] fields = spec.Split(' ');
        HashSet<string> seen = [];
        foreach (var p in args.EnumerateObject())
        {
            if (!seen.Add(p.Name) || !fields.Contains(p.Name) && !fields.Contains(p.Name + "?")) return false;
            var v = p.Value;
            switch (p.Name)
            {
                case "limit":
                case "wait_seconds":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) ||
                        (p.Name == "limit" ? n is < 1 or > 100 : n is < 0 or > 25)) return false;
                    break;
                case "reply_to_notification_id":
                case "notification_id":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var id) || id < 1) return false;
                    break;
                case "options":
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is < 2 or > 8) return false;
                    foreach (var option in v.EnumerateArray())
                    {
                        if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("label", out var label) ||
                            label.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(label.GetString())) return false;
                        HashSet<string> keys = [];
                        foreach (var item in option.EnumerateObject())
                            if (!keys.Add(item.Name) || item.Name is not ("label" or "details") || item.Value.ValueKind != JsonValueKind.String ||
                               item.Value.GetString()!.Length > (item.Name == "label" ? 40 : 2000)) return false;
                    }
                    break;
                case "allow_free_text":
                    if (v.ValueKind is not (JsonValueKind.False or JsonValueKind.True)) return false;
                    break;
                default:
                    if (v.ValueKind != JsonValueKind.String || v.GetString() is not string s ||
                        (string.IsNullOrWhiteSpace(s) && p.Name is not ("title" or "text")) ||
                        s.Length > (p.Name switch { "question" => 2000, "text" => 65536, "cwd" => 4096, _ => 512 })) return false;
                    if (p.Name == "kind" && tool == Notify && s is not ("done" or "info" or "error")) return false;
                    if (p.Name == "since" && !v.TryGetDateTimeOffset(out _)) return false;
                    if (p.Name == "text" && (Encoding.UTF8.GetByteCount(s) > 65536 || tool == Reply && s.Trim().Length == 0)) return false;
                    break;
            }
        }
        return fields.Where(f => !f.EndsWith('?')).All(seen.Contains) &&
            (tool != Notify || seen.Contains("project") != seen.Contains("cwd"));
    }
}
