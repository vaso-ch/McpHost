using System.Globalization;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Cut(string EpisodeId,string SourceId,string Version,int Start,int End,int Speed,bool Mute,int Origin)
    {
        public int Duration => (int)Math.Round((End-Start)*100d/Speed);
    }
    private sealed record Revision(string ProjectId,string EditId,int Number,int Duration,Cut[] Cuts,JsonElement Plan);
    private string RevisionFile(Project p,string id,int n) => Data($"edit-{p.ProjectId}-{Id(id)}-{n}.json");
    private Revision GetEdit(Project p,JsonElement a) =>
        Read<Revision>(RevisionFile(p,a.S("edit_id"),a.N("revision",1,1)));
    private sealed record Portable(string EpisodeId,string SourceId,int Start,int End,string Sha256);
    private object Export(Project p,Revision saved)
    {
        var selection = GetSelection(p,saved.Plan.S("selection_id"));
        if (saved.Plan.Get("cuts").EnumerateArray().Any(c => c.S("sync_id") != "")) throw new Problem("reconfirm_angles_locally");
        var episodes = selection.Episodes.Where(e => saved.Cuts.Any(c => c.EpisodeId == e.EpisodeId)).Select(e =>
        {
            var s = Find(p,e.SourceId);
            if (e.Version != Version(p,s)) throw new Problem("source_changed");
            var digest = Index<Analysis>(p,s,"analysis")?.ContentHash ?? throw new Problem("scan_before_export");
            return new Portable(e.EpisodeId,s.SourceId,e.Start,e.End,digest);
        }).ToArray();
        return new { saved.EditId, revision = saved.Number, duration_ms = saved.Duration,
            plan = PortablePlan(saved.Plan,p.ProjectId,selection.SelectionId,episodes) };
    }
    private Selection Import(Project p,JsonElement plan,JsonElement map)
    {
        var entries = plan.Get("episodes").Deserialize<Portable[]>(Json);
        if (entries == null || entries.Length is 0 or > 48) throw new Problem("invalid_manifest");
        var episodes = new List<Episode>();
        foreach (var e in entries)
        {
            var s = Find(p,map.S(e.SourceId,e.SourceId));
            if (Index<Analysis>(p,s,"analysis")?.ContentHash is not { Length:64 } digest || digest != e.Sha256)
                throw new Problem("content_mismatch_scan_or_map_sources");
            if (!System.Text.RegularExpressions.Regex.IsMatch(e.EpisodeId,@"\AE\d{3}\z") ||
                e.Start<0 || e.End<=e.Start || e.End>Index<Media>(p,s,"probe")!.Duration)
                throw new Problem("invalid_manifest");
            episodes.Add(new(e.EpisodeId,s.SourceId,e.Start,e.End,Version(p,s),"import"));
        }
        return new(p.ProjectId,NewId(),[..episodes]);
    }
    private object Edit(Project p,JsonElement a)
    {
        var action = a.S("action");
        if (action == "list") return Page(Directory.EnumerateFiles(home,$"edit-{p.ProjectId}-*.json")
            .Order().Select(Read<Revision>).Select(x => new { x.EditId,revision = x.Number,duration_ms = x.Duration }),a);
        if (action is "get" or "export")
        {
            var saved = GetEdit(p,a);
            if (action == "export") return Export(p,saved);
            return new { saved.EditId,revision = saved.Number,duration_ms = saved.Duration,saved.Plan };
        }
        if (action is not ("validate" or "save" or "import")) throw new Problem("invalid_action");
        var plan = a.Get("plan");
        bool importing = action == "import" && plan.Get("episodes").ValueKind == JsonValueKind.Array;
        if (plan.N("schema") != 1 || !importing && plan.S("project_id") != p.ProjectId) throw new Problem("project_mismatch_map_sources_locally");
        var selection = importing ? Import(p,plan,a.Get("source_map")) : GetSelection(p,plan.S("selection_id"));
        if (importing) plan = PortablePlan(plan,p.ProjectId,selection.SelectionId);
        var cuts = new List<Cut>();
        foreach (var item in plan.Get("cuts").EnumerateArray())
        {
            if (item.EnumerateObject().Any(x => x.Name is not ("episode_id" or "in_ms" or "out_ms" or "speed_percent" or "mute" or "extend" or "sync_id" or "confirm_angle")))
                throw new Problem("unknown_cut_option");
            var episode = selection.Episodes.SingleOrDefault(x => x.EpisodeId == item.S("episode_id")) ?? throw new Problem("unknown_episode");
            var source = Find(p,episode.SourceId);
            if (Version(p,source) != episode.Version) throw new Problem("source_changed");
            var media = Index<Media>(p,source,"probe") ?? throw new Problem("missing_metadata");
            int earliest=item.B("extend") ? -episode.Start : 0;
            int start = checked(episode.Start+item.N("in_ms",0,earliest));
            int end = checked(episode.Start+item.N("out_ms",-1,earliest));
            if (start >= end || end > (item.B("extend") ? media.Duration : episode.End) || end-start < 40 ||
                item.Get("out_ms").ValueKind == JsonValueKind.Undefined) throw new Problem("invalid_cut");
            int speed = item.N("speed_percent",100,50,200);
            if (item.S("sync_id") is { Length: > 0 } syncId)
            {
                var map = Read<Alignment>(Data($"sync-{p.ProjectId}-{Id(syncId)}.json"));
                if (!item.B("confirm_angle") || map.First != episode.SourceId || map.VersionA != episode.Version)
                    throw new Problem("unconfirmed_alignment");
                if (start < map.FromMs || end > map.ToMs) throw new Problem("outside_alignment");
                source = Find(p,map.Second);
                if (map.VersionB != Version(p,source)) throw new Problem("source_changed");
                media = Index<Media>(p,source,"probe") ?? throw new Problem("missing_metadata");
                start = checked((int)Math.Round(start*map.Scale+map.Shift));
                end = checked((int)Math.Round(end*map.Scale+map.Shift));
                if (start < 0 || end > media.Duration || end <= start) throw new Problem("no_overlap");
            }
            cuts.Add(new(episode.EpisodeId,source.SourceId,Version(p,source),start,end,speed,item.B("mute"),media.Origin));
            if (cuts.Count > 60) throw new Problem("too_many_cuts");
        }
        var effects = Options(p,plan,cuts);
        int duration = effects.Film.Duration;
        plan=BindImages(plan,effects.Images);
        string id = a.S("edit_id",NewId());
        int revision = a.N("revision",0,0,99999);
        if (revision > 0 && !File.Exists(RevisionFile(p,id,revision))) throw new Problem("revision_conflict");
        if (action == "validate") return new { valid = true, duration_ms = duration };
        lock (gate)
        {
            var file = RevisionFile(p,id,revision+1);
            if (File.Exists(file)) throw new Problem("revision_conflict");
            if (importing) Save(Data($"selection-{selection.SelectionId}.json"),selection,false);
            Save(file,new Revision(p.ProjectId,id,revision+1,duration,[..cuts],plan),false);
        }
        return new { edit_id = id, revision = revision+1,duration_ms = duration };
    }
    private static double Rate(string rational)
    {
        var pair = rational.Split('/');
        return pair.Length == 2 && Number(pair[1]) > 0 ? Number(pair[0])/Number(pair[1]) : 0;
    }
    private async Task<object> Render(Project p,Job job,CancellationToken ct)
    {
        bool preview=job.Args.S("preset","preview")=="preview" && config.UseProxies;
        try { return await Encode(p,job,preview,ct); }
        catch (Problem e) when (preview && job.UsingProxy && e.Message is "ffmpeg_failed" or "render_mismatch" or "ffmpeg_access_violation")
        {
            ct.ThrowIfCancellationRequested();
            job.Phase="retry_original";
            job.Processed=0;
            return await Encode(p,job,false,ct);
        }
    }
    private async Task<object> Encode(Project p,Job job,bool preview,CancellationToken ct)
    {
        var a = job.Args;
        var edit = GetEdit(p,a);
        job.Total = edit.Duration;
        int h = a.S("preset","preview") switch
        {
            "preview" => 720, "hd" => 1080, "uhd" => 2160, _ => throw new Problem("invalid_preset")
        };
        int w = h*16/9;
        var effects=Options(p,edit.Plan,edit.Cuts);
        bool vertical=a.S("format",effects.Vertical ? "9:16" : "16:9") switch
        {
            "9:16" => true, "16:9" => false, _ => throw new Problem("invalid_format")
        };
        if (vertical) (w,h)=(h,w);
        long limit=a.N("target_max_mb",0,1,100000)*1000000L;
        var proxies=new Dictionary<string,(string Path,Media Info)>();
        var media = new List<(string Path,Media M)>();
        foreach (var cut in edit.Cuts)
        {
            var source = Find(p,cut.SourceId);
            if (Version(p,source) != cut.Version) throw new Problem("source_changed");
            var m = await Metadata(p,source,ct);
            if (m.Transfer is not ("" or "bt709" or "smpte170m" or "iec61966-2-1") || m.Primaries == "bt2020")
                throw new Problem("unsupported_transfer_hdr_or_log");
            var path=PathFor(p,source);
            if (preview)
            {
                if (!proxies.TryGetValue(path,out var pair))
                {
                    var candidate=await Proxy(path,m,ct);
                    var info=candidate.Path==path ? m : await Probe(candidate.Path,ct);
                    pair=m.AudioStreams>0 && info.AudioStreams==0 ? (path,m) : (candidate.Path,info);
                    proxies.Add(path,pair);
                }
                if (pair.Path!=path) job.UsingProxy=true;
                media.Add(pair);
            }
            else media.Add((path,m));
        }
        var rates = media.Select(x => (int)Math.Round(Rate(x.M.Fps))).Distinct().ToArray();
        int fps = a.S("fps","auto") switch
        {
            "auto" when rates.Length > 1 => throw new Problem("mixed_fps_choose_25_30_50_60"),
            "auto" => rates[0] is 30 or 60 ? 30 : 25,"25" => 25,"30" => 30,"50" => 50,"60" => 60,
            _ => throw new Problem("invalid_fps")
        };
        CheckSpace(edit.Duration*5000L);
        string output = $"render-{edit.EditId}-{edit.Number}-{NewId()}.mp4", tmp = Data(output+".part");
        // Round cumulative boundaries once. Both tracks use the same output frame grid.
        int boundary=0,groupStart=0;
        int FrameAt(int ms)=>(int)Math.Round(ms*fps/1000d);
        var args=new List<string>();
        var filters=new List<string>();
        var scripts=new List<string>();
        int extra=edit.Cuts.Length;
        var overlays=edit.Plan.Get("overlays");
        string video="v0",sound="a0";
        var groups=new List<string>();
        string Seconds(int frames)=>(frames/(double)fps).ToString("0.########",CultureInfo.InvariantCulture);
        try
        {
            for (int i=0;i<edit.Cuts.Length;i++)
            {
                var cut=edit.Cuts[i];
                var (path,m)=media[i];
                if (i!=0) args.AddRange(InputOptions);
                args.AddRange(["-ss",Sec(cut.Start),"-t",Sec(cut.End-cut.Start),"-threads","1","-i",path]);
            }
            for (int i=0;i<edit.Cuts.Length;i++)
            {
                var cut=edit.Cuts[i];
                var m=media[i].M;
                var span=effects.Film.Cuts[i];
                int next=FrameAt(span.End);
                int fadeFrames=FrameAt(span.FadeIn);
                if (i>0 && fadeFrames==0)
                {
                    groups.Add($"[{video}][{sound}]");
                    groupStart=FrameAt(span.Start);
                    if (span.GapBefore>0)
                    {
                        int gapFrames=groupStart-boundary;
                        filters.Add($"color=c=black:s={w}x{h}:r={fps},trim=end_frame={gapFrames},setsar=1[card{i}]");
                        filters.Add($"anullsrc=r=48000:cl=stereo,atrim=end_sample={gapFrames*48000/fps}[quiet{i}]");
                        groups.Add($"[card{i}][quiet{i}]");
                    }
                }
                int frames=next-(fadeFrames==0 ? groupStart : boundary-fadeFrames);
                if (frames<=0) throw new Problem("cut_shorter_than_frame");
                int samples=frames*48000/fps;
                var speed=(cut.Speed/100d).ToString(CultureInfo.InvariantCulture);
                string fit=vertical ?
                    $"scale={w}:{h}:force_original_aspect_ratio=increase:force_divisible_by=2:reset_sar=1,crop={w}:{h}" :
                    $"scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2:reset_sar=1,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2";
                string picture=$"[{i}:V:0]setpts=(PTS-STARTPTS)/{speed},{fit},setsar=1,format=yuv420p,fps={fps},"+
                    $"tpad=stop_mode=clone:stop_duration=1,trim=end_frame={frames},setpts=PTS-STARTPTS";
                filters.Add(picture+$",settb=1/{fps}[v{i}]");
                int delay=m.AudioStreams==0 ? 0 : Math.Max(0,m.AudioStart[m.DefaultAudio]-cut.Start);
                var audio=m.AudioStreams==0 || cut.Mute || delay>=cut.End-cut.Start
                    ? "anullsrc=r=48000:cl=stereo" :
                    $"[{i}:a:{m.DefaultAudio}]asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo,adelay={delay}:all=1,atempo={speed},apad";
                filters.Add($"{audio},atrim=end_sample={samples},afade=t=in:ns=240,afade=t=out:ss={samples-240}:ns=240,asetpts=N/SR/TB[a{i}]");
                if (fadeFrames==0) { video="v"+i; sound="a"+i; }
                else if (i>0)
                {
                    string effect=effects.Transition=="crossfade" ? "fade" : "fadeblack";
                    filters.Add($"[{video}][v{i}]xfade=transition={effect}:duration={Seconds(fadeFrames)}:offset={Seconds(boundary-groupStart-fadeFrames)}[mixv{i}]");
                    filters.Add($"[{sound}][a{i}]acrossfade=ns={fadeFrames*48000/fps}[mixa{i}]");
                    video="mixv"+i;
                    sound="mixa"+i;
                }
                boundary=next;
            }
            groups.Add($"[{video}][{sound}]");
            if (groups.Count>1)
            {
                filters.Add(string.Concat(groups)+$"concat=n={groups.Count}:v=1:a=1[outv][outa]");
                video="outv";
                sound="outa";
            }
            if (overlays.ValueKind==JsonValueKind.Object || effects.Film.Maps.Length>0)
            {
                string name="instruments-"+NewId()+".ass";
                scripts.Add(name);
                await File.WriteAllTextAsync(Data(name),DrawFilm(p,edit,effects,vertical,ct),ct);
                video=MapBackgrounds(effects,video,w,h,args,filters,ref extra);
                filters.Add($"[{video}]ass={name}[hud]");
                video="hud";
            }
            video=AddPictures(p,effects.Images,video,w,h,fps,args,filters,scripts,ref extra,ct);
            if (effects.Music!=null)
            {
                args.AddRange([..InputOptions,"-stream_loop","-1","-i",effects.Music]);
                filters.Add($"[{extra}:a:0]aresample=48000,aformat=channel_layouts=stereo,atrim=end_sample={boundary*48000/fps},asetpts=N/SR/TB,volume={effects.Volume}/100[bed]");
                string program=sound,music="bed";
                if (effects.Duck is { } duck)
                {
                    filters.Add($"[{sound}]asplit[main][key]");
                    filters.Add(FormattableString.Invariant($"[bed][key]sidechaincompress=threshold={duck.Threshold}:ratio={duck.Ratio}:attack={duck.Attack}:release={duck.Release}[duck]"));
                    program="main";
                    music="duck";
                }
                filters.Add($"[{program}][{music}]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.96:latency=1[score]");
                sound="score";
            }
            args.AddRange(["-filter_complex_threads","2"]);
            string graph=string.Join(';',filters);
            if (graph.Length+args.Sum(x=>x.Length+3)>26000)
            {
                var file="filters-"+NewId()+".txt";
                scripts.Add(file);
                await File.WriteAllTextAsync(Data(file),graph,ct);
                args.AddRange(["-/filter_complex",file]);
            }
            else args.AddRange(["-filter_complex",graph]);
            args.AddRange(["-map","["+video+"]","-map","["+sound+"]",
                "-map_metadata","-1","-c:v","libx264","-pix_fmt","yuv420p","-threads","4","-preset","veryfast","-c:a","aac","-b:a","128k"]);
            long bitrate=limit==0 ? 0 : Math.Min(100000,(long)(limit*7.45/edit.Duration)-140);
            for (int attempt=0;;attempt++)
            {
                if (limit!=0 && bitrate<100) throw new Problem("target_too_small");
                string[] rate=limit==0 ? ["-crf","20"] : ["-b:v",bitrate+"k","-maxrate",bitrate+"k","-bufsize",bitrate+"k"];
                await Ffmpeg([..args,..rate,"-progress","pipe:2","-movflags","+faststart","-f","mp4",tmp],ct,log:line =>
                {
                    if (line.StartsWith("out_time_us=",StringComparison.Ordinal) && long.TryParse(line.AsSpan(12),out var us))
                        job.Processed=Math.Clamp(us/1000,0,job.Total);
                });
                long bytes=new FileInfo(tmp).Length;
                if (limit==0 || bytes<=limit) break;
                if (attempt>=2) throw new Problem("target_size_exceeded");
                bitrate=(long)(bitrate*(limit/(double)bytes)*.85);
                File.Delete(tmp);
            }
            job.Phase="verify";
            var check=await Probe(tmp,ct);
            if (check.Height!=h || check.Width!=w || check.AudioStreams!=1 ||
                Math.Abs(check.Duration-edit.Duration)>1000d/fps+2) throw new Problem("render_mismatch");
            await Ffmpeg(["-xerror","-i",tmp,"-f","null","-"],ct);
            ct.ThrowIfCancellationRequested();
            await using (var verified=File.OpenRead(tmp))
                job.RenderHash=await System.Security.Cryptography.SHA256.HashDataAsync(verified,ct);
            job.RenderFile=output;
            File.Move(tmp,Data(output));
            job.Processed=job.Total;
            return new { file=output,duration_ms=check.Duration,fps,width=w,height=h,bytes=new FileInfo(Data(output)).Length,
                proxies=proxies.Count(x=>x.Key!=x.Value.Path),proxy_fallback=!preview && job.UsingProxy,faststart=true,warning=rates.Length>1 ? "mixed_frame_cadence" :
                media.Any(x=>x.M.Transfer=="") ? "color_unverified" : null };
        }
        finally
        {
            File.Delete(tmp);
            foreach (var script in scripts) File.Delete(Data(script));
        }
    }
}
