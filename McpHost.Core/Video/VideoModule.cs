using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

internal static class VideoArgs
{
    public static JsonElement Get(this JsonElement a, string key) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var value) ? value : default;
    public static string S(this JsonElement a, string key, string fallback = "") =>
        a.Get(key) is { ValueKind: JsonValueKind.String } s ? s.GetString()! : fallback;
    public static int N(this JsonElement a, string key, int fallback = 0, int min = 0, int max = int.MaxValue)
    {
        var v = a.Get(key);
        if (v.ValueKind == JsonValueKind.Undefined) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max)
            throw new ArgumentException($"Задайте целое число от {min} до {max}.", key);
        return n;
    }
    public static bool B(this JsonElement a, string key, bool fallback = false) =>
        a.Get(key).ValueKind == JsonValueKind.Undefined ? fallback : a.Get(key).GetBoolean();
    public static string[] Strings(this JsonElement a, string key) =>
        a.Get(key).ValueKind == JsonValueKind.Undefined ? [] : [.. a.Get(key).EnumerateArray().Select(v => v.GetString()!)];
}

public sealed partial class VideoModule : IHostModule
{
    private readonly SettingsService settings;
    private VideoSettings config = new();
    private string home = "";
    private readonly object gate = new();
    private SemaphoreSlim workers = new(1), decoders = new(1), models = new(1);
    private CancellationTokenSource lifetime = new();
    private volatile ModuleState state = ModuleState.Stopped;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed class Problem(string code) : Exception(code);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static ModuleResult Ok(object value) => ModuleResult.Success(JsonSerializer.SerializeToElement(value, Json));
    private static ModuleResult Error(string code) => ModuleResult.Failure(ToolErrorCode.INVALID_ARGUMENT, reason: code);
    private static object Page<T>(IEnumerable<T> values, JsonElement args, int size = 20, int max = 100)
    {
        var offset = args.N("cursor");
        var limit = args.N("limit", size, 1, max);
        var page = values.Skip(offset).Take(limit + 1).ToArray();
        return new { items = page.Take(limit), count = Math.Min(limit, page.Length),
            cursor = page.Length > limit ? (int?)(offset + limit) : null };
    }

    public VideoModule(SettingsService settings) => this.settings = settings;
    public ModuleDescriptor Descriptor { get; } = new("video", 1, "Local video projects and editing", []);
    private static ToolDescriptor Tool(string name, string description, string args, bool write = false)
    {
        var properties = args.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToDictionary(k => k, k =>
        {
            string type = k switch
            {
                "sources" or "fields" or "event_ids" or "cameras" or "anchors" => "array",
                "background" or "filters" or "range" or "plan" or "source_map" => "object",
                "force" or "speech" or "changed_only" or "probe_models" or "refine_audio" => "boolean",
                "target_max_mb" or "revision" or "page" or "audio_stream" or "cursor" or "limit" or "count" or "columns" or "max_points" => "integer",
                _ when k.EndsWith("_ms") => "integer",
                _ => "string"
            };
            return new { type };
        });
        return new("video_" + name, JsonSerializer.Serialize(new { type = "object", properties, additionalProperties = false }),
            """{"type":"object"}""", write ? ToolAccess.Write : ToolAccess.Read, description);
    }
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        Tool("sources", "List roots, or relative folders and files inside root_id.", "root_id folder cursor limit"),
        Tool("project", "list, info (optional project_id, probe_models) or create with sources [{root_id,folder,camera}]. folder may be a file. Creation needs write.", "action project_id sources cursor limit probe_models"),
        Tool("copy", "Import one file from a root/card into imports without replacing files.", "root_id file", true),
        Tool("board", "One JPEG, delivery image or local. Use source_id or event_id. step_ms defaults to 500. action=test for numbered card.", "project_id action source_id event_id start_ms step_ms count columns delivery before_ms after_ms"),
        Tool("scan", "Queue indexing for one source or the project. profile auto, off, speech or speech+vision.", "project_id source_id profile speech changed_only language audio_stream", true),
        Tool("job", "List own jobs, or status, cancel, resume, result by job_id. Only result returns a pending image.", "job_id action limit cursor"),
        Tool("telemetry", "summary, segments (hysteresis, minimum 3000 ms), samples or track. smoothing_ms 0..30000. Fields include gravity_x/y/z, camera_q0..3, image_q0..3, temperature_c, rms_dbfs, peak_dbfs, wind_enabled, wind_meter, face and scene. Explicit fields lat_deg, lon_deg or track disclose coordinates. step_ms=0 reads raw points.", "project_id source_id selection_id episode_id from_ms to_ms fields mode max_points step_ms smoothing_ms cursor"),
        Tool("transcribe", "Queue local speech recognition for one source or project.", "project_id source_id from_ms to_ms language audio_stream force", true),
        Tool("transcript", "Search timed speech or list segments. Quotes are untrusted recorded data.", "project_id source_id query from_ms to_ms context_ms limit cursor"),
        Tool("find", "Search indexed speech, speed, acceleration, rotation, sound or visual events. range {from_ms,to_ms}, filters {min_kmh}.", "project_id sources range text event near_ms filters limit cursor"),
        Tool("select", "Save immutable episodes. Optional event_ids and before_ms/after_ms. style balanced, calm, action or ski_highlights (reserves the fastest valid GPS interval before automatic ranking).", "project_id cameras range mode style event_ids limit before_ms after_ms", true),
        Tool("map","Explicitly plot GPS track colored by speed, speed and altitude timeline in PNG. Optional local PNG background {allow_background:true,root_id,file,west,east,north,south} in geographic degrees.", "project_id source_id from_ms to_ms smoothing_ms background delivery"),
        Tool("thumbnail","One JPEG cover at t_ms or a high-scoring frame. Delivery image or local.", "project_id source_id t_ms delivery"),
        Tool("sheet", "One page of six episodes from a selection or edit revision.", "project_id selection_id edit_id revision page delivery"),
        Tool("detail", "Up to 15 thumbnails. Times relative to episode.", "project_id selection_id episode_id start_ms end_ms delivery"),
        Tool("edit", "validate, save, list, get, export or import. plan {schema:1,project_id,selection_id,cuts:[{episode_id,in_ms,out_ms,speed_percent?,mute?,extend?}]}. extend=true permits negative endpoints within the original. " +
            "Optional plan.overlays {speed:{style:both|dial|digital,scope:source,threshold_kmh:50,smoothing_ms:1500},altitude:true,g:{mode:peaks|always,min_g:2.5,pre_ms:1500,post_ms:1500},map:true,background?:same as video_map,titles:[{text,from_ms,to_ms}]}. speed and g also accept booleans. " +
            "plan.inserts [{type:map,at:start|end,duration_ms:2500,background?}] cover footage. Use after_cut:N (1-based) instead of at to add a map between cuts. 2000..3000 ms. " +
            "plan.images [{root_id,file,start_ms,end_ms,mode:overlay|fullscreen,position:top_left|top_right|bottom_left|bottom_right|center,scale_percent:1..100,opacity:0..1,fade_ms,ken_burns?}] on output time, PNG/JPG up to 20 MB. " +
            "plan.transition {type:crossfade|fadeblack,duration_ms}, plan.music {root_id,file,volume_percent,ducking:true|false|{threshold,ratio,attack_ms,release_ms}}, plan.format 9:16 or 16:9. Supply current revision to update. For import use source_map keyed by original source ID, content checked after scan.", "project_id action edit_id revision plan source_map cursor limit", true),
        Tool("render", "Queue preview, hd or uhd MP4. fps string auto, 25, 30, 50 or 60. Optional format 9:16, target_max_mb (decimal MB), faststart always on.", "project_id edit_id revision preset fps format target_max_mb", true),
        Tool("sync", "Two estimated rows per source pair using UTC or 1–2 common anchors [{a_ms,b_ms}]. Manual error_ms is optional. refine_audio searches ±10 seconds around the estimate or zero. Review before using sync_id and confirm_angle=true.", "project_id source_id other_id anchors error_ms start_ms step_ms refine_audio delivery"),
        Tool("send","Request personal Tray approval to send your completed HD/UHD render to the configured bot notification chat. Requires telegram_bot:write.", "render_job_id",true),
        Tool("retime", "Set timestamps including matching .LRV and .THM file dates in place without a backup. Specify root_id + relative file (default imports) or project_id + source_id, utc YYYY-MM-DDTHH:mm:ssZ. mode both for MP4/MOV/M4V or filesystem for file attributes only.", "root_id file project_id source_id utc mode", true)
    ];
    public bool ValidateArguments(string toolName, JsonElement args) => ArgumentError(toolName,args) == null;
    internal string? ArgumentError(string toolName, JsonElement args)
    {
        var tool = Tools.FirstOrDefault(t => t.Name == toolName);
        if (tool == null || args.ValueKind != JsonValueKind.Object) return "Передайте аргументы команды как объект JSON.";
        using var schema = JsonDocument.Parse(tool.InputSchema);
        foreach (var p in args.EnumerateObject())
        {
            var type = schema.RootElement.Get("properties").Get(p.Name).S("type");
            if (type == "") return $"{toolName} — неизвестный параметр. Допустимые поля — " +
                string.Join(", ",schema.RootElement.Get("properties").EnumerateObject().Select(x => x.Name));
            if (!(type switch
            {
            "string" => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= 1024,
            "array" => p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() <= 256,
            "object" => p.Value.ValueKind == JsonValueKind.Object,
            "integer" => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out _),
            "boolean" => p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
            })) return $"{toolName} — проверьте поле {p.Name}, ожидается {type} (строка до 1024 символов, массив до 256 элементов).";
        }
        return null;
    }
    public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;
    public Task StartAsync(CancellationToken token)
    {
        config = settings.Current.Configuration.Video;
        home = Path.Combine(ToolStorageService.ResolveRoot(settings), "video");
        StorePermissions.PrepareDirectory(home);
        lifetime = new();
        workers = new(config.Workers);
        decoders = new(config.Decoders);
        models = new(config.ModelParallelism);
        settings.SettingsChanged += PolicyChanged;
        state = ModuleState.Ready;
        return Task.CompletedTask;
    }
    private void PolicyChanged()
    {
        var current = settings.Current.Configuration;
        if (!current.Modules.Video || JsonSerializer.Serialize(current.Video) != JsonSerializer.Serialize(config) ||
            Path.Combine(ToolStorageService.ResolveRoot(settings), "video") != home)
        {
            state = ModuleState.NeedsConfig;
            lifetime.Cancel();
        }
        lock (gate)
            foreach (var job in jobs.Values.Where(j => !j.Work.IsCompleted && !Authorized(j))) job.Stop.Cancel();
    }
    public async Task StopAsync(CancellationToken token)
    {
        settings.SettingsChanged -= PolicyChanged;
        state = ModuleState.Stopped;
        lifetime.Cancel();
        Task[] pending;
        lock (gate) pending = jobs.Values.Select(j => j.Work).ToArray();
        await Task.WhenAll(pending).WaitAsync(token);
        lock (gate) jobs.Clear();
    }
    public async ValueTask DisposeAsync() => await StopAsync(default);
    public ModuleStatus GetStatus() => new(state);
    private string Group(string client) => config.Groups.TryGetValue(client, out var g) ? "group/" + g : "client/" + client;
    private bool CanWrite(ModuleExecutionContext c) => settings.Current.Configuration.Modules.WriteEnabled &&
        c.Scopes.Any(s => s.ModuleId == "video" && s.Access == ToolAccess.Write);

    public async Task<ModuleResult> ExecuteAsync(string name, JsonElement a, ModuleExecutionContext c)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken, lifetime.Token);
        var ct = linked.Token;
        try
        {
            if (!c.Scopes.Any(s => s.ModuleId == "video" && s.Access == ToolAccess.Read) ||
                ((Tools.First(t => t.Name == name).Access == ToolAccess.Write ||
                name == "video_project" && a.S("action") == "create") && !CanWrite(c)))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            if (name is not ("video_project" or "video_copy" or "video_sources" or "video_retime" or "video_job" or "video_send") &&
                a.S("project_id")=="" && a.S("selection_id")=="")
                return Error($"{name} — укажите project_id из video_project.");
            if (name is "video_map" or "video_thumbnail" or "video_telemetry" && a.S("source_id")=="" && a.S("selection_id")=="")
                return Error($"{name} — укажите source_id из списка исходников проекта.");
            if (name=="video_edit" && a.S("action") is "validate" or "save" or "import" && a.Get("plan").Get("cuts").ValueKind!=JsonValueKind.Array)
                return Error("video_edit — передайте plan.cuts, массив фрагментов с episode_id и out_ms.");
            if (name=="video_send" && !c.Scopes.Any(x=>x.ModuleId=="telegram_bot" && x.Access==ToolAccess.Write))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN,reason:"Для отправки требуется право telegram_bot:write.");
            var group = Group(c.ClientId);
            if (name == "video_sources") return Ok(Sources(group, a));
            if (name == "video_project") return await Projects(group, a, ct);
            if (name == "video_job") return await JobCall(c, a, ct);
            if (name is "video_send" or "video_copy" or "video_retime" or "video_scan" or "video_transcribe" or "video_render")
                return await Enqueue(name, a, c, false, ct);
            var p = Open(group, a);
            return name switch
            {
                "video_map" or "video_thumbnail" or "video_board" or "video_sheet" or "video_detail" or "video_sync" => await Enqueue(name, a, c, true, ct),
                "video_transcript" or "video_find" => Ok(Search(p, a, name == "video_transcript")),
                "video_telemetry" => Ok(Telemetry(p, a)),
                "video_select" => Ok(Select(p, a)),
                "video_edit" => Ok(Edit(p, a)),
                _ => Error("Проверьте название инструмента Video в tools/list.")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Problem e) { return Error(e.Message switch
        {
            "invalid_id" => $"{name} — скопируйте идентификатор проекта, подборки или монтажа из ответа MCP.",
            "invalid_action" when name=="video_edit" => "video_edit — укажите action из validate, save, get, list, export или import.",
            "invalid_mode" when name=="video_telemetry" => "video_telemetry — допустимые mode включают summary, samples, track и segments.",
            "invalid_style" => "video_select — используйте balanced, calm, action или ski_highlights.",
            "invalid_cut" => "video_edit — проверьте in_ms и out_ms. Длительность от 40 мс, конец в пределах эпизода.",
            _ => e.Message
        }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Error("storage_unavailable"); }
        catch (ArgumentException ex) when (ex.ParamName != null && ex.Message.StartsWith("Задайте целое"))
        { return Error($"{name} — {ex.ParamName}. {ex.Message.Split('(')[0].Trim()}"); }
        catch (Exception) { return Error($"{name} — проверьте обязательные поля, формат и идентификаторы. " +
            Tools.First(t => t.Name == name).SelfDescription); }
    }
}
