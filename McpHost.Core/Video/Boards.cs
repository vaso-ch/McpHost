using System.Text.Json;
using System.Text.RegularExpressions;
using McpHost.Contracts.Modules;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Sheet(string ProjectId, string PageId, string File, int Width, int Height, int Count, int[] Times,
        Alignment? Mapping);
    private sealed record Budget(int Generation, List<string> Pages, long Pixels);
    private Budget Usage(string projectId)
    {
        var path = Data($"budget-{Id(projectId)}.json");
        if (File.Exists(path) && Read<Budget>(path) is { } b && b.Generation == config.BudgetGeneration) return b;
        return new(config.BudgetGeneration, [], 0);
    }
    private object BudgetInfo(Project p)
    {
        lock (gate)
        {
            var b = Usage(p.ProjectId);
            return new { issued = b.Pages.Count, remaining = Math.Max(0,config.ImageLimit-b.Pages.Count),
                max_images = config.ImageLimit, max_pixels = 1500000, max_bytes = 1048576, viewed = b.Pages.Distinct(), b.Pixels };
        }
    }
    private ModuleResult Deliver(Job j, ModuleExecutionContext c, CancellationToken ct)
    {
        if (j.Sheet is not { } sheet) return Error(j.Failure ?? "no_sheet");
        var path = Data(sheet.File);
        var local = j.Args.S("delivery") == "local";
        var bytes = File.ReadAllBytes(path);
        var result = Ok(new { sheet.PageId, sheet.Count, sheet.Times, sheet.Width, sheet.Height, bytes = bytes.Length,
            sync_id = sheet.Mapping != null ? sheet.PageId : null, basis = sheet.Mapping?.Basis,
            accuracy = sheet.Mapping == null ? null : sheet.Mapping.ErrorMs.HasValue ? "owner_estimate" : "unknown",
            error_ms = sheet.Mapping?.ErrorMs, shift_ms = sheet.Mapping?.Shift, scale = sheet.Mapping?.Scale,
            fit_residual_ms = sheet.Mapping?.FitResidualMs, valid_from_ms = sheet.Mapping?.FromMs, valid_to_ms = sheet.Mapping?.ToMs,
            local = local ? path : null });
        if (local) return result;
        if (bytes.Length > 1048576 || 4*((bytes.Length+2)/3) + 8192 > c.Limits.MaxResponseBytes)
            return Ok(new { local = path, sheet.Count, reason = "transport_limit" });
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!Authorized(j)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            var b = Usage(sheet.ProjectId);
            if (b.Pages.Count >= config.ImageLimit) return Ok(new { reason = "budget_exhausted", remaining = 0 });
            b.Pages.Add(sheet.PageId);
            Save(Data($"budget-{sheet.ProjectId}.json"), b with { Pixels = b.Pixels + sheet.Width*sheet.Height });
            return result with { Jpeg = bytes, IsPng = sheet.File.EndsWith(".png",StringComparison.Ordinal) };
        }
    }
    private sealed record Tile(Source Source, int Time, string Label, int Origin, int Slot);
    private async Task<Sheet> Board(Project p, string name, JsonElement a, CancellationToken ct)
    {
        if (a.S("delivery","image") is not ("image" or "local")) throw new Problem("invalid_delivery");
        if (name is "video_map" or "video_thumbnail") return await Illustration(p,name,a,ct);
        var tiles = new List<Tile>();
        Alignment? alignment = null;
        int columns = 4, w = 256, h = 174;
        bool test = a.S("action") == "test";
        if (test) { columns = 1; w = 320; h = 160; }
        else if (name == "video_sync") (tiles,alignment) = await Sync(p,a,ct);
        else if (name == "video_board")
        {
            var e = a.S("event_id") == "" ? null : EventById(p,a.S("event_id"));
            var s = Find(p,e?.SourceId ?? a.S("source_id"));
            var m = await Metadata(p,s,ct);
            int start = e == null ? a.N("start_ms") : Math.Max(0,e.StartMs-a.N("before_ms",2000));
            int step = a.N("step_ms",500,1), count = a.N("count",20,1,30);
            if (e != null && a.Get("after_ms").ValueKind != JsonValueKind.Undefined)
                step = Math.Max(1,checked(e.EndMs+a.N("after_ms")-start)/count);
            columns = Math.Min(count,a.N("columns",4,1,6));
            for (long t = start; t < m.Duration && tiles.Count < count; t += step)
                tiles.Add(new(s,(int)t,s.SourceId[..6],0,tiles.Count));
        }
        else
        {
            var episodes = a.S("edit_id") == "" ? GetSelection(p,a.S("selection_id")).Episodes :
                GetEdit(p,a).Cuts.Select(c => new Episode(c.EpisodeId,c.SourceId,c.Start,c.End,c.Version,"edit")).ToArray();
            if (name == "video_detail")
            {
                var e = episodes.Single(x => x.EpisodeId == a.S("episode_id"));
                var start = a.N("start_ms");
                var end = a.N("end_ms",e.End-e.Start,1,e.End-e.Start);
                if (start >= end) throw new Problem("empty_range");
                columns = 5; h = 268;
                var source = Find(p,e.SourceId);
                if (Version(p,source) != e.Version) throw new Problem("source_changed");
                for (int i=0;i<15;i++) tiles.Add(new(source,e.Start+start+(end-start)*i/15,e.EpisodeId,e.Start,i));
            }
            else
            {
                int row = 0;
                foreach (var e in episodes.Skip((a.N("page",1,1,1000)-1)*6).Take(6))
                {
                    var s = Find(p,e.SourceId);
                    if (Version(p,s) != e.Version) throw new Problem("source_changed");
                    for (int i=0;i<4;i++) tiles.Add(new(s,e.Start+(e.End-e.Start)*(1+3*i)/12,e.EpisodeId,e.Start,4*row+i));
                    row++;
                }
            }
        }
        if (!test && tiles.Count == 0) throw new Problem("empty_range");
        int rows = test ? 1 : tiles.Max(t => t.Slot)/columns+1;
        var pageId = Hash("sheet6"+p.ProjectId+name+columns+JsonSerializer.Serialize(tiles)+JsonSerializer.Serialize(alignment)+
            string.Join(",",tiles.Select(t => Version(p,t.Source)).Distinct()));
        var filename = $"sheet-{pageId}.jpg";
        var cache = Data(filename+".json");
        if (File.Exists(cache) && File.Exists(Data(filename))) return Read<Sheet>(cache);
        int width = columns*w, height = rows*h;
        var canvas = new byte[width*height*3];
        var labels = new List<string>();
        var times = new List<int>();
        var seen = new HashSet<(string,int,string)>();
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        bool mono = !test && File.Exists(Path.Combine(fonts,"consolab.ttf"));
        string font = Path.Combine(fonts,mono ? "consolab.ttf" : File.Exists(Path.Combine(fonts,"arialbd.ttf")) ? "arialbd.ttf" : "arial.ttf")
            .Replace('\\','/').Replace(":",@"\:");
        string draw = $"drawtext=fontfile='{font}':text=";
        if (test) labels.Add(draw+"4729:fontsize=88:fontcolor=white:x=(w-tw)/2:y=(h-th)/2");
        var cameras=p.Sources.Select(s=>s.Camera).Distinct().ToArray();
        foreach (var tile in tiles)
        {
            var (rgb,pts) = await Frame(PathFor(p,tile.Source),tile.Time,w,h-24,ct);
            if (rgb.Length == 0 || !seen.Add((tile.Source.SourceId,pts,tile.Label))) continue;
            int slot = name == "video_board" ? times.Count : tile.Slot;
            int x = slot%columns*w, y = slot/columns*h;
            for (int i=0;i<h-24;i++) Buffer.BlockCopy(rgb,i*w*3,canvas,((y+i)*width+x)*3,w*3);
            var camera=tile.Source.Camera;
            if (camera.Length>5) camera="C"+(Array.IndexOf(cameras,camera)+1);
            var label = $"{tile.Label[..Math.Min(6,tile.Label.Length)]} {camera} {pts-tile.Origin}ms";
            if (!Regex.IsMatch(label,@"\A[\p{L}\d _-]+\z")) throw new Problem("invalid_label");
            int fontSize = mono ? Math.Min(21,440/label.Length) : Math.Min(18,340/label.Length);
            labels.Add(draw+$"'{label}':fontsize={fontSize}:fontcolor=white:x={x+4}:y={y+h-12}-th/2");
            times.Add(pts);
        }
        if (alignment != null && times.Count != 8) throw new Problem("incomplete_alignment");
        if (times.Count == 0 && !test) throw new Problem(name == "video_board" ? "empty_range" : "no_frames");
        if (name=="video_board" && !test && (times.Count+columns-1)/columns<rows)
        {
            height=(times.Count+columns-1)/columns*h;
            Array.Resize(ref canvas,width*height*3);
        }
        var ratio = Math.Min(1,Math.Sqrt(1500000d/(width*height)));
        int outputWidth = (int)(width*ratio)/2*2, outputHeight = (int)(height*ratio)/2*2;
        byte[] jpeg = [];
        foreach (int quality in new[] { 3,6,10,16 })
        {
            jpeg = await Ffmpeg(["-f","rawvideo","-pixel_format","rgb24","-video_size",$"{width}x{height}","-i","pipe:0",
                "-vf",string.Join(',',labels)+$",scale={outputWidth}:{outputHeight}","-frames:v","1","-q:v",quality.ToString(),
                "-threads:v","1","-c:v","mjpeg","-f","image2pipe","pipe:1"],ct,stdin:canvas);
            if (jpeg.Length <= 700000) break;
        }
        if (jpeg.Length is 0 or > 1048576) throw new Problem("jpeg_size");
        var sheet = new Sheet(p.ProjectId,pageId,filename,outputWidth,outputHeight,test ? 1 : times.Count,[..times],alignment);
        lock (gate)
        {
            if (alignment != null) Save(Data($"sync-{p.ProjectId}-{pageId}.json"),alignment);
            if (!File.Exists(Data(filename))) File.WriteAllBytes(Data(filename),jpeg);
            Save(cache,sheet);
            PruneSheets();
        }
        return sheet;
    }
    private void PruneSheets()
    {
        foreach (var old in new DirectoryInfo(home).GetFiles("sheet-*").Where(f=>f.Extension is ".jpg" or ".png")
            .OrderByDescending(x => x.LastWriteTimeUtc).Skip(128))
        {
            File.Delete(Safe(old.FullName));
            File.Delete(Safe(old.FullName + ".json"));
        }
    }
    private async Task<(byte[] Bytes,int Time)> Frame(string path,int time,int w,int h,CancellationToken ct)
    {
        int? pts = null;
        var bytes = await Ffmpeg(["-ss",Sec(time),"-copyts","-start_at_zero","-i",path,"-map","0:V:0",
            "-vf",$"settb=1/1000,showinfo,scale={w}:{h}:force_original_aspect_ratio=decrease:reset_sar=1,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2",
            "-frames:v","1","-fps_mode","passthrough","-threads:v","1","-pix_fmt","rgb24","-f","rawvideo","pipe:1"],ct,log:line =>
            {
                // Integer PTS retains milliseconds even when pts_time is printed with few significant digits.
                if (pts == null && line.Contains("showinfo",StringComparison.Ordinal) &&
                    Regex.Match(line,@"\bn:\s*0\s+pts:\s*(-?\d+)") is { Success:true } match &&
                    int.TryParse(match.Groups[1].Value,out var actual)) pts=actual;
            });
        return bytes.Length == w*h*3 && pts.HasValue ? (bytes,pts.Value) : ([],0);
    }
}
