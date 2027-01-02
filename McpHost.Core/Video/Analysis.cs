using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Feature(int T, int Motion, int Sharp, int Dark, int Bright, ulong Shape);
    private sealed record Analysis(string Input, string Proxy, string Warning, List<Feature> Frames, List<Event> Events, int[] Pts, string ContentHash);
    private sealed record Event(string EventId, string SourceId, int StartMs, int EndMs, string Kind, string Quality,
        string? Text = null, double? Value = null, string? Model = null, string? Language = null, int? Stream = null,
        double? Confidence = null);
    private static Event Mark(Source s,int start,int end,string kind,string quality,string? text = null,double? value = null) =>
        new(Hash($"{s.SourceId}/{start}/{end}/{kind}/{text}"),s.SourceId,start,end,kind,quality,text,value);
    private string IndexFile(Project p, Source s,string type) =>
        Data($"{(type switch {
            "channels" => "channels-v3",
            "tags" => "tags-"+Hash($"vision4/{config.VisionModel}/{config.VisionRevision}"),
            _ => type
        })}-{Version(p,s)}.json");
    private T? Index<T>(Project p,Source s,string type) where T:class
    {
        var file = IndexFile(p,s,type);
        return File.Exists(file) ? Read<T>(file) : null;
    }
    private object Capabilities(Project p,Source s)
    {
        try
        {
            var m = Index<Media>(p,s,"probe");
            if (m == null) return new { state = "pending" };
            var analysis = Index<Analysis>(p,s,"analysis");
            var channels = Index<Channels>(p,s,"channels");
            string State(string k) => m.Gpmd < 0 ? "absent" : channels == null ? "pending" :
                channels.Coverage.TryGetValue(k,out var ch) ? ch.Valid > 0 ? "available" : "no_valid_samples" :
                channels.Partial ? "read_error" : "absent";
            return new { video = true, duration_ms = m.Duration, m.Width,m.Height,m.Rotation,m.TimeBase,m.Fps,m.Rate,
                m.Sar,m.Transfer,m.Space,m.Primaries,m.AudioStreams,m.DefaultAudio, proxy = analysis?.Proxy,
                pts_count = analysis?.Pts.Length, warning = analysis?.Warning, gpmf = m.Gpmd >= 0, gps = State("gps"), accelerometer = State("accl"),
                gyro = State("gyro"), gravity=State("gravity"),camera_orientation=State("camera_orientation"),
                image_orientation=State("image_orientation"),temperature=State("temperature"),audio_level=State("audio"),
                wind=State("wind"),faces=State("face"),scene=State("scene"),reliable_utc = channels?.ReliableUtc, partial = channels?.Partial };
        }
        catch (Exception) { return new { state = "read_error" }; }
    }
    private async Task<object> Scan(Project p,Job j,CancellationToken ct)
    {
        var a = j.Args;
        var onlySpeech = j.Name == "video_transcribe";
        var profile = onlySpeech ? "speech" : a.S("profile","auto");
        if (profile is not ("off" or "auto" or "speech" or "speech+vision")) throw new Problem("invalid_profile");
        bool speech = onlySpeech || a.B("speech", profile != "off" && (profile != "auto" || config.AsrModel != ""));
        bool vision = profile == "speech+vision" || profile == "auto" && !config.LightProfile && config.VisionModel != "";
        var queue = new List<(Source Source,Media Media)>();
        var warnings = new HashSet<string>();
        var audio = new List<object>();
        j.Phase = "probe";
        foreach (var s in a.S("source_id") == "" ? p.Sources : new[] { Find(p,a.S("source_id")) })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var media = await Metadata(p,s,ct);
                queue.Add((s,media));
                j.Total += media.Duration;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                j.Errors++;
                warnings.Add(ex is Problem ? ex.Message : "probe_error");
            }
        }
        var planned = new List<(Source,Media)>();
        foreach (var (s,m) in queue)
        {
            ct.ThrowIfCancellationRequested();
            CheckSpace();
            try
            {
                string path = PathFor(p,s);
                if (!onlySpeech)
                {
                    j.Phase = "analysis";
                    var (input,warning) = config.UseProxies ? await Proxy(path,m,ct) : (path,"");
                    var fingerprint = Hash(Version(p,s)+input+VersionOf(input));
                    var old = Index<Analysis>(p,s,"analysis");
                    if (old?.Input == fingerprint && a.B("changed_only",true)) j.Cached++;
                    else
                    {
                        var file = IndexFile(p,s,"analysis");
                        await using var original = File.OpenRead(path);
                        var digest = Convert.ToHexString(await SHA256.HashDataAsync(original,ct));
                        var times = await PresentationTimes(path,m,ct);
                        List<Feature> frames;
                        try
                        {
                            frames = await Features(input,ct,input == path && m.Height >= 1080);
                        }
                        catch (Exception) when (input != path && !ct.IsCancellationRequested)
                        {
                            warning = "damaged_proxy";
                            input = path;
                            frames = await Features(path,ct,m.Height >= 1080);
                        }
                        j.Decodes++;
                        var events = m.AudioStreams > 0 ? await Sound(path,s,m,m.DefaultAudio,0,m.Duration,ct) : [];
                        if (file != IndexFile(p,s,"analysis")) throw new Problem("source_changed");
                        if (times.Length > 0)
                            for (int i=0;i<frames.Count;i++)
                            {
                                int index = Array.BinarySearch(times,frames[i].T);
                                frames[i] = frames[i] with { T = times[index < 0 ? Math.Max(0,~index-1) : index] };
                            }
                        Save(file,new Analysis(fingerprint,input == path ? "original" : "lrv",warning,frames,events,times,digest));
                    }
                    if (warning.Length > 0) warnings.Add(warning);
                    if (m.Gpmd >= 0 && (!File.Exists(IndexFile(p,s,"channels")) || !a.B("changed_only",true)))
                    {
                        j.Phase = "telemetry";
                        await Extract(p,s,m,ct);
                    }
                    if (vision) planned.Add((s,m));
                }
                if (speech)
                {
                    j.Phase = "speech";
                    if (m.AudioStreams == 0)
                    {
                        warnings.Add("no_audio");
                        audio.Add(new { s.SourceId, state = "no_audio" });
                    }
                    else
                    {
                        int stream = a.N("audio_stream",config.AudioStream ?? m.DefaultAudio,0,m.AudioStreams-1);
                        if (stream < 0 || stream >= m.AudioStreams) throw new Problem("invalid_audio_stream");
                        audio.Add(new { s.SourceId, stream, start_ms = m.AudioStart[stream], language = a.S("language","ru") });
                        await Transcribe(p,s,m,a,stream,ct);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                j.Errors++;
                warnings.Add(ex is Problem ? ex.Message : "analysis_error");
            }
            j.Processed += m.Duration;
        }
        j.Phase = "vision";
        int quota = config.VisionLimit;
        foreach (var (s,m) in planned)
        {
            if (quota == 0) break;
            try { quota -= await Tag(p,s,m,Math.Min(quota,Math.Max(1,config.VisionLimit/planned.Count)),ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add(ex is Problem ? ex.Message : "vision_error");
                j.Errors++;
                break;
            }
        }
        return new { sources = queue.Count, warnings, audio, vision_views = config.VisionLimit-quota };
    }

    private async Task<List<Feature>> Features(string path,CancellationToken ct,bool accelerate)
    {
        if (accelerate && OperatingSystem.IsWindows())
        {
            try { return await DecodeFeatures(path,["-hwaccel","d3d11va"],ct); }
            catch (Problem ex) when (ex.Message is "ffmpeg_failed" or "no_frames" or "ffmpeg_access_violation")
            {
                ct.ThrowIfCancellationRequested();
            }
        }
        return await DecodeFeatures(path,["-threads","4"],ct);
    }
    private async Task<List<Feature>> DecodeFeatures(string path,string[] decoder,CancellationToken ct)
    {
        const int width = 256, height = 192;
        var result = new List<Feature>();
        await Ffmpeg(["-xerror",..decoder,"-i",path,"-map","0:V:0","-vf",
            "fps=2:start_time=0:round=up,scale=256:192:force_original_aspect_ratio=decrease:reset_sar=1,pad=256:192:(ow-iw)/2:(oh-ih)/2:color=gray",
            "-threads:v","1","-pix_fmt","gray","-f","rawvideo","pipe:1"],ct,async stream =>
        {
            byte[] frame = new byte[width*height], previous = new byte[width*height];
            while (await stream.ReadAtLeastAsync(frame,frame.Length,false,ct) == frame.Length)
            {
                int motion = 0, sharp = 0, dark = 0, bright = 0;
                ulong shape = 0;
                for (int i = 1; i < frame.Length; i++)
                {
                    motion += Math.Abs(frame[i]-previous[i]);
                    sharp += Math.Abs(frame[i]-frame[i-1]);
                    if (frame[i] < 20) dark++;
                    if (frame[i] > 248) bright++;
                }
                for (int y=0;y<8;y++)
                    for (int x=0;x<8;x++)
                    {
                        int pos = (y*24+12)*width+x*32;
                        shape = (shape << 1) | (frame[pos+8] > frame[pos+24] ? 1UL : 0UL);
                    }
                int length = frame.Length;
                result.Add(new(result.Count*500,result.Count == 0 ? 0 : motion/length,sharp*100/length,
                    dark*100/length,bright*100/length,shape));
                (previous,frame) = (frame,previous);
                if (result.Count > 200000) throw new Problem("source_too_long");
            }
        });
        if (result.Count == 0) throw new Problem("no_frames");
        return result;
    }
    private static string TimedAudio(int rate) => $"aresample={rate}:async=1:first_pts=0:min_hard_comp=0.05";
    private async Task<List<Event>> Sound(string path,Source s,Media m,int streamIndex,int from,int to,CancellationToken ct)
    {
        var levels = new List<double>();
        await Ffmpeg(["-ss",Sec(from),"-i",path,"-t",Sec(to-from),"-map",$"0:a:{streamIndex}",
            "-af",TimedAudio(8000),"-ac","1","-ar","8000","-f","s16le","pipe:1"],ct,async stream =>
        {
            var buffer = new byte[4000];
            while (await stream.ReadAtLeastAsync(buffer,buffer.Length,false,ct) == buffer.Length)
            {
                double power = 0;
                for (int i=0;i<buffer.Length;i+=2)
                {
                    int sample = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i));
                    power += sample*sample;
                }
                levels.Add(10*Math.Log10(1+power/2000));
            }
        });
        var events = new List<Event>();
        int start = -1;
        for (int i=0;i<levels.Count;i++)
        {
            var around = levels.Skip(Math.Max(0,i-12)).Take(24).Order().ToArray();
            var baseline = around[around.Length/2];
            int t = from+i*250;
            if (levels[i] > Math.Max(42,baseline+13) && (i == 0 || levels[i-1] <= baseline+13))
                events.Add(Mark(s,t,t+250,"sound","measured",value:levels[i]-baseline));
            if (levels[i] > 35 && start < 0) start = t;
            if (start >= 0 && (levels[i] <= 35 || i == levels.Count-1))
            {
                int end = Math.Min(m.Duration,levels[i] <= 35 ? t : t+250);
                if (end-start >= 5000) events.Add(Mark(s,start,end,"sustained_audio","measured") with { Stream = streamIndex });
                start = -1;
            }
        }
        return events;
    }
}
