using System.Text;
using System.Text.Json;
using McpHost.Core.Diagnostics;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using McpHost.StdioShim;

namespace McpHost.Notify;

public static class Program
{
    private const string Help = """
        McpHost.Notify <command> [--config-path DIR] [--key-id ID]
        codex [--completed-only] <event-json>
        notify --kind done|info|error --project NAME --title TITLE (--text-file FILE | --stdin)
        decision --project NAME --question-file FILE --option LABEL --option LABEL [--no-free-text]
        decision-get ID [--wait MINUTES]   (0..35, poll every five minutes)
        reply --as AGENT (--text-file FILE | --stdin) [--reply-to ID]
        """;

    public static JsonElement? ParseCodex(string json, bool completedOnly = false)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(json);
        if (!data.TryGetProperty("type", out var type) || type.GetString() != "agent-turn-complete") return null;
        var text = data.GetProperty("last-assistant-message").GetString() ?? "";
        const string marker = "[task-done]";
        if (completedOnly && !text.TrimStart().StartsWith(marker, StringComparison.Ordinal)) return null;
        if (text.TrimStart().StartsWith(marker, StringComparison.Ordinal)) text = text.TrimStart()[marker.Length..].TrimStart();
        string title = "";
        if (data.TryGetProperty("input-messages", out var inputs) && inputs.ValueKind == JsonValueKind.Array)
            foreach (var input in inputs.EnumerateArray()) if (input.ValueKind == JsonValueKind.String) title = input.GetString()!;
        if (title.Length > 120) title = title[..(char.IsHighSurrogate(title[119]) ? 119 : 120)];
        string turn = data.GetProperty("turn-id").GetString()!;
        if (string.IsNullOrWhiteSpace(turn)) return null;
        if (Encoding.UTF8.GetByteCount(text) > 65536)
        {
            Encoding.UTF8.GetEncoder().Convert(text.AsSpan(), new byte[65533], false, out int used, out _, out _);
            text = text[..used].TrimEndHighSurrogate() + "…";
        }
        return JsonSerializer.SerializeToElement(new
        {
            kind = "done",
            source = "codex",
            cwd = data.GetProperty("cwd").GetString(),
            thread_id = data.GetProperty("thread-id").GetString(),
            turn_id = turn,
            title,
            text,
            dedupe_key = "codex:" + turn
        });
    }

    private static string TrimEndHighSurrogate(this string s) => s.Length > 0 && char.IsHighSurrogate(s[^1]) ? s[..^1] : s;
    public static async Task<int> Main(string[] args)
    {
        if (args.Any(a => a.StartsWith("--", StringComparison.Ordinal) && a != "--key-id" &&
            new[] { "key", "token", "secret", "password", "bearer", "webhook", "authorization" }.Any(part => a.Contains(part, StringComparison.OrdinalIgnoreCase))))
            return 2;
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Help); return 0; }
        bool codex = args.FirstOrDefault() == "codex";
        SettingsService? settings = null;
        using var timeout = new CancellationTokenSource(codex ? TimeSpan.FromMilliseconds(3600) : TimeSpan.FromSeconds(40));
        try
        {
            string verb = args[0];
            var values = new Dictionary<string, string>();
            var options = new List<string>();
            string? positional = null;
            string allowed = verb switch
            {
                "codex" => "--completed-only",
                "decision" => "--project --question-file --option --no-free-text",
                "decision-get" => "--wait",
                "notify" => "--kind --project --title --text-file --stdin",
                "reply" => "--as --reply-to --text-file --stdin",
                _ => throw new ArgumentException()
            };
            for (int i = 1; i < args.Length; i++)
            {
                string name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal))
                {
                    if (positional != null || verb is not ("decision-get" or "codex")) throw new ArgumentException();
                    positional = name; continue;
                }
                if (name is not ("--config-path" or "--key-id") && !allowed.Split(' ').Contains(name)) throw new ArgumentException();
                string value = name is "--stdin" or "--no-free-text" or "--completed-only" ? "true" : args[++i];
                if (name == "--option") options.Add(value); else values.Add(name, value);
            }
            string Need(string name) => values.TryGetValue("--" + name, out string? x) && !string.IsNullOrWhiteSpace(x) ? x : throw new ArgumentException();
            string Text()
            {
                if (values.ContainsKey("--stdin") == values.ContainsKey("--text-file")) throw new ArgumentException();
                return values.ContainsKey("--stdin") ? Console.In.ReadToEnd() : File.ReadAllText(Need("text-file"), Encoding.UTF8);
            }
            string tool;
            JsonElement input;
            int minutes = 0;
            string dedupe = Guid.NewGuid().ToString("D");
            switch (verb)
            {
                case "codex":
                    tool = "telegram_bot_notify";
                    if (ParseCodex(positional!, values.ContainsKey("--completed-only")) is not JsonElement parsed) return 0;
                    input = parsed; break;
                case "notify":
                    tool = "telegram_bot_notify";
                    input = JsonSerializer.SerializeToElement(new
                    {
                        kind = Need("kind"),
                        source = "mcphost",
                        project = Need("project"),
                        title = Need("title"),
                        text = Text(),
                        dedupe_key = dedupe
                    }); break;
                case "decision":
                    tool = "telegram_bot_ask_decision";
                    input = JsonSerializer.SerializeToElement(new
                    {
                        project = Need("project"),
                        source = "codex",
                        question = File.ReadAllText(Need("question-file"), Encoding.UTF8),
                        options = options.Select(label => new { label }),
                        allow_free_text = !values.ContainsKey("--no-free-text"),
                        dedupe_key = dedupe
                    }); break;
                case "decision-get":
                    tool = "telegram_bot_get_decision";
                    if (positional == null || !int.TryParse(values.GetValueOrDefault("--wait", "0"), out minutes) || minutes is < 0 or > 35)
                        throw new ArgumentException();
                    timeout.CancelAfter(TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(40));
                    input = JsonSerializer.SerializeToElement(new { decision_id = positional }); break;
                case "reply":
                    tool = "telegram_bot_agent_reply";
                    Dictionary<string, object> reply = new() { ["agent"] = Need("as"), ["text"] = Text(), ["dedupe_key"] = dedupe };
                    if (values.ContainsKey("--reply-to")) reply["reply_to_notification_id"] = long.Parse(Need("reply-to"));
                    input = JsonSerializer.SerializeToElement(reply); break;
                default: return 2;
            }
            settings = new(new SettingsStore(values.GetValueOrDefault("--config-path")));
            if (!settings.Reload().Success || settings.Current.Protection != SecretProtection.DpapiCurrentUser) throw new InvalidOperationException();
            string profile = verb == "reply" ? "grok-agents" : "codex-notify";
            var key = McpConnectionSnippet.ActiveHermesKeys(settings.Current, DateTimeOffset.UtcNow)
                .First(k => k.Role == KeyRole.Client && (values.TryGetValue("--key-id", out var keyId) ? k.KeyId == keyId : k.ClientId == profile));
            if (settings.Diagnostics.Sanitizer.ContainsKnownSecret(input)) throw new ArgumentException();
            using var bridge = new StdioBridge(settings, key.KeyId);
            try
            {
                var data = await bridge.CallAsync(tool, input, TimeSpan.FromMinutes(minutes), timeout.Token);
                if (!codex) Console.WriteLine(verb == "decision" ? data.GetProperty("decision_id").GetString() : data.GetRawText());
            }
            catch (Exception error) when (codex && error is IOException or HttpRequestException or OperationCanceledException)
            {
                BotNotifySpool.Save(settings, key.KeyId, input);
                settings.Diagnostics.Log(DiagnosticCode.ShimFailure);
            }
            return 0;
        }
        catch (Exception)
        {
            settings?.Diagnostics.Log(DiagnosticCode.ShimFailure);
            if (codex) return 0;
            Console.Error.WriteLine("Command failed. Check --help, client permissions and host status.");
            return 1;
        }
    }
}
