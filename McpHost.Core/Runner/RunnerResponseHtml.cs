using System.Net;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Runner;

/// <summary>Builds a local, escaped HTML view of one sanitized MCP response.</summary>
public static class RunnerResponseHtml
{
    private const int MaximumRows = 2000;
    private const int GroupSize = 50;
    public const string Shell = """
        <!doctype html><html><head><meta charset='utf-8'><meta http-equiv='X-UA-Compatible' content='IE=edge'>
        <style>body{font:13px Segoe UI,Arial,sans-serif;color:#17212e;margin:12px;background:#fff}
        table{border-collapse:collapse;width:100%;margin:4px 0 10px}th,td{border:1px solid #d9e0e7;padding:5px 7px;text-align:left;vertical-align:top;word-break:break-word}
        th{background:#eef3f8}tr:nth-child(even){background:#f8fafc}h3{margin:0 0 8px}button{border:0;background:none;color:#0759a5;cursor:pointer;padding:2px;font:inherit;text-align:left}
        .nested{margin:4px 0 6px 16px;border-left:2px solid #d9e0e7;padding-left:8px}.null{color:#7a5266}.muted{color:#64748b}.string{white-space:pre-wrap}</style>
        <script>function toggle(id){var x=document.getElementById(id);var b=document.getElementById('b'+id);if(x.style.display==='none'){x.style.display='block';b.innerText='− hide';}else{x.style.display='none';b.innerText='+ show';}}
        function setResponse(html){document.getElementById('content').innerHTML=html;}</script></head><body><div id='content'></div></body></html>
        """;

    public static string Render(string json) => Shell.Replace("<div id='content'></div>",
        "<div id='content'>" + RenderBody(json) + "</div>", StringComparison.Ordinal);
    public static string RenderBody(string json) => new Builder().Render(json);

    private sealed class Builder
    {
        private readonly StringBuilder _html = new();
        private int _nextId;
        public string Render(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) _html.Append("<span class='muted'>No response yet.</span>");
            else
            {
                try
                {
                    using var document = JsonDocument.Parse(json);
                    var root = document.RootElement;
                    var selected = root.TryGetProperty("error", out var error) ? error :
                        root.TryGetProperty("result", out var result) ? result.TryGetProperty("structuredContent", out var content) ? content : result : root;
                    _html.Append("<h3>").Append(root.TryGetProperty("error", out _) ? "Error" : "Result").Append("</h3>");
                    Node(selected, 0);
                    if (root.ValueKind == JsonValueKind.Object && (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)))
                    {
                        _html.Append("<div class='muted'>JSON-RPC envelope</div>");
                        Collapsed(root, 0);
                    }
                }
                catch (JsonException) { _html.Append("<span class='muted'>The response is not valid JSON. Open Raw JSON.</span>"); }
                catch (InvalidOperationException) { _html.Append("<span class='muted'>The response is not an object. Open Raw JSON.</span>"); }
            }
            return _html.ToString();
        }

        private void Node(JsonElement value, int depth)
        {
            if (depth > 12) { _html.Append("<span class='muted'>Deep value: see Raw JSON.</span>"); return; }
            switch (value.ValueKind)
            {
                case JsonValueKind.Object: Object(value, depth); break;
                case JsonValueKind.Array: Array(value, depth); break;
                case JsonValueKind.String: _html.Append("<span class='string'>").Append(Escape(value.GetString())).Append("</span>"); break;
                case JsonValueKind.Null: _html.Append("<span class='null'>null</span>"); break;
                default: _html.Append(Escape(value.GetRawText())); break;
            }
        }

        private void Object(JsonElement value, int depth)
        {
            _html.Append("<table><tbody>");
            var count = 0;
            foreach (var property in value.EnumerateObject())
            {
                if (count++ >= MaximumRows) { _html.Append("<tr><td colspan='2'>More fields in Raw JSON.</td></tr>"); break; }
                _html.Append("<tr><th>").Append(Escape(property.Name)).Append("</th><td>");
                Child(property.Value, depth + 1);
                _html.Append("</td></tr>");
            }
            if (count == 0) _html.Append("<tr><td class='muted'>Empty object</td></tr>");
            _html.Append("</tbody></table>");
        }

        private void Array(JsonElement value, int depth)
        {
            var length = value.GetArrayLength();
            if (length == 0) { _html.Append("<span class='muted'>Empty list</span>"); return; }
            var columns = value[0].ValueKind == JsonValueKind.Object
                ? value[0].EnumerateObject().Select(item => item.Name).Take(16).ToArray() : [];
            var tabular = columns.Length > 0 && value.EnumerateArray().Take(Math.Min(length, 50))
                .All(item => item.ValueKind == JsonValueKind.Object);
            var visible = Math.Min(length, MaximumRows);
            for (var start = 0; start < visible; start += GroupSize)
            {
                var end = Math.Min(start + GroupSize, visible);
                if (start > 0) GroupStart($"Rows {start + 1}–{end}");
                _html.Append("<table><thead><tr>");
                if (tabular) foreach (var column in columns) _html.Append("<th>").Append(Escape(column)).Append("</th>");
                else _html.Append("<th>#</th><th>Value</th>");
                _html.Append("</tr></thead><tbody>");
                for (var i = start; i < end; i++)
                {
                    _html.Append("<tr>");
                    if (tabular)
                    {
                        foreach (var column in columns)
                        {
                            _html.Append("<td>");
                            if (value[i].ValueKind == JsonValueKind.Object && value[i].TryGetProperty(column, out var cell)) Child(cell, depth + 1);
                            _html.Append("</td>");
                        }
                    }
                    else { _html.Append("<td>").Append(i + 1).Append("</td><td>"); Child(value[i], depth + 1); _html.Append("</td>"); }
                    _html.Append("</tr>");
                }
                _html.Append("</tbody></table>");
                if (start > 0) GroupEnd();
            }
            if (length > visible) _html.Append("<p class='muted'>Showing ").Append(visible).Append(" of ").Append(length).Append(" rows. Full data is in Raw JSON.</p>");
        }

        private void Child(JsonElement value, int depth)
        {
            if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) Collapsed(value, depth);
            else Node(value, depth);
        }

        private void Collapsed(JsonElement value, int depth)
        {
            GroupStart(value.ValueKind == JsonValueKind.Array ? $"List ({value.GetArrayLength()})" : "Object");
            Node(value, depth + 1);
            GroupEnd();
        }

        private void GroupStart(string label)
        {
            var id = "r" + ++_nextId;
            _html.Append("<button id='b").Append(id).Append("' onclick=\"toggle('").Append(id).Append("')\">+ show ")
                .Append(Escape(label)).Append("</button><div class='nested' id='").Append(id).Append("' style='display:none'>");
        }
        private void GroupEnd() => _html.Append("</div>");
        private static string Escape(string? text) => WebUtility.HtmlEncode(text ?? "");
    }
}
