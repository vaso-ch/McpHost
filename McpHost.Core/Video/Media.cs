using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    internal Action<Process, bool>? ObserveMediaProcess { get; init; }
    private string? lastProcessFailure;
    private string? lastFailureStage;
    internal static string ProcessFailure(string tool,int code) => code == unchecked((int)0xc0000005)
        ? tool + "_access_violation" : tool + "_failed";
    private static string Sec(double ms) => (ms / 1000).ToString("0.######", CultureInfo.InvariantCulture);
    private static double Number(string s, double fallback = 0) =>
        double.TryParse(s, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : fallback;
    private static int Ms(string s) => checked((int)Math.Round(Number(s)*1000));
    private long Free => new DriveInfo(Path.GetPathRoot(home)!).AvailableFreeSpace;
    private void CheckSpace(long additional = 0)
    {
        if (Free - additional < 128L*1024*1024) throw new Problem("low_disk_space");
    }
    private string? Binary(string name)
    {
        string[] roots = config.BinDirectory.Length > 0 ? [config.BinDirectory] :
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries);
        return roots.Where(Path.IsPathFullyQualified).Where(d => !d.StartsWith(@"\\"))
            .Select(d => Path.Combine(d,name + (OperatingSystem.IsWindows() ? ".exe" : ""))).FirstOrDefault(File.Exists);
    }
    private async Task<object> Diagnostics(CancellationToken ct)
    {
        bool ffmpeg = Binary("ffmpeg") != null, probe = Binary("ffprobe") != null;
        string encoders = "", dec = "";
        if (ffmpeg)
        {
            try
            {
                encoders = Encoding.UTF8.GetString(await Run("ffmpeg",["-hide_banner","-encoders"],ct));
                dec = Encoding.UTF8.GetString(await Run("ffmpeg",["-hide_banner","-decoders"],ct));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { ffmpeg = false; }
        }
        return new { ffmpeg, ffprobe = probe, h264 = encoders.Contains("libx264"), aac = encoders.Contains(" aac "),
            jpeg = encoders.Contains(" mjpeg "), hevc_decode = dec.Contains(" hevc "), free_bytes = Free,
            last_process_failure = Volatile.Read(ref lastProcessFailure),
            last_failure_stage = Volatile.Read(ref lastFailureStage),
            hint = ffmpeg && probe ? null : "Install FFmpeg with ffprobe and set video.binDirectory, then restart host." };
    }

    // Only fixed local demuxers and protocols. No shell, playlists, concat or network inputs.
    private static readonly string[] InputOptions = ["-protocol_whitelist","file,pipe","-format_whitelist",
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpegts,rawvideo,image2pipe,png_pipe,jpeg_pipe,wav,mp3,flac,ogg,aac"];
    private Task<byte[]> Ffmpeg(string[] args, CancellationToken ct, Func<Stream,Task>? consume = null,
        Action<string>? log = null, byte[]? stdin = null) =>
        Run("ffmpeg",["-nostdin","-hide_banner","-nostats","-loglevel",log == null ? "error" : "info","-n",
            "-threads","1","-filter_threads","1",..InputOptions,..args],ct,consume,log,stdin);
    private async Task<byte[]> Run(string tool, string[] args, CancellationToken ct, Func<Stream,Task>? consume = null,
        Action<string>? log = null, byte[]? stdin = null)
    {
        var exe = Binary(tool) ?? throw new Problem(tool + "_missing");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null };
        if (Directory.Exists(home)) start.WorkingDirectory = home;
        start.Environment.Remove("FFREPORT");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        await decoders.WaitAsync(ct);
        try
        {
            using var process = Process.Start(start) ?? throw new Problem("start_failed");
            using var job = MediaProcessJob.Attach(process);
            ObserveMediaProcess?.Invoke(process,tool == "ffmpeg" && args.Contains("-i"));
            void Kill()
            {
                try { if (!process.HasExited) process.Kill(true); } catch (Exception) { }
            }
            using var abort = ct.Register(Kill);
            using var monitoring = new CancellationTokenSource();
            string? resourceFailure = null;
            async Task Monitor()
            {
                var started = Stopwatch.GetTimestamp();
                var limit = tool == "ffprobe" ? 600 : args.Contains("-frames:v") ? 45 : 7200;
                try
                {
                    while (!process.HasExited)
                    {
                        await Task.Delay(1000,monitoring.Token);
                        process.Refresh();
                        if (process.HasExited) return;
                        if (process.WorkingSet64 > 4096L*1024*1024) resourceFailure = "decoder_memory_limit";
                        else if (Free < 128L*1024*1024) resourceFailure = "low_disk_space";
                        else if (Stopwatch.GetElapsedTime(started).TotalSeconds > limit) resourceFailure = tool + "_timeout";
                        if (resourceFailure != null) { Kill(); return; }
                    }
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { }
            }
            var monitor = Monitor();
            async Task Drain()
            {
                while (await process.StandardError.ReadLineAsync(ct) is { } line)
                    if (line.Length < 4096) log?.Invoke(line);
            }
            async Task Write()
            {
                if (stdin == null) return;
                await process.StandardInput.BaseStream.WriteAsync(stdin,ct);
                process.StandardInput.Close();
            }
            var stderr = Drain();
            var write = Write();
            using var data = new MemoryStream();
            var stream = process.StandardOutput.BaseStream;
            try
            {
                if (consume != null) await consume(stream);
                else
                {
                    var buffer = new byte[65536];
                    int n;
                    while ((n = await stream.ReadAsync(buffer, ct)) > 0)
                    {
                        if (data.Length + n > 16*1024*1024) throw new Problem("media_output_limit");
                        data.Write(buffer,0,n);
                    }
                }
                try { await Task.WhenAll(write, stderr, process.WaitForExitAsync(ct)); }
                catch (IOException) when (process.HasExited && process.ExitCode != 0) { }
                ct.ThrowIfCancellationRequested();
                if (resourceFailure != null || process.ExitCode != 0)
                {
                    var failure = resourceFailure ?? ProcessFailure(tool,process.ExitCode);
                    if (resourceFailure != null || failure.EndsWith("_access_violation",StringComparison.Ordinal))
                    {
                        string stage = tool=="ffprobe" ? "probe" : args.Contains("-filter_complex") ? "render" :
                            args.Contains("mjpeg") ? "jpeg" : args.Contains("-frames:v") ? "frame" :
                            args.Contains("wav") || args.Contains("s16le") ? "audio" :
                            args.Contains("-hwaccel") ? "hardware_decode" : "software_decode";
                        Volatile.Write(ref lastFailureStage,stage);
                        Volatile.Write(ref lastProcessFailure,failure);
                    }
                    throw new Problem(failure);
                }
                return data.ToArray();
            }
            finally
            {
                monitoring.Cancel();
                Kill();
                await process.WaitForExitAsync();
                if (runningJob.Value is { } current)
                {
                    try { Interlocked.Add(ref current.Cpu,(long)process.TotalProcessorTime.TotalMilliseconds); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
                await monitor;
                try { await Task.WhenAll(stderr, write); } catch (Exception) { }
            }
        }
        finally { decoders.Release(); }
    }

    internal sealed record Media(int Duration, int Origin, int VideoStart, string TimeBase, string Fps, string Rate,
        int Width, int Height, string Sar, int Rotation, int AudioStreams, int DefaultAudio, int[] AudioStart,
        string Transfer, string Primaries, string Space, int Gpmd, DateTimeOffset? CreationTime);
    internal async Task<Media> Probe(string file, CancellationToken ct)
    {
        var bytes = await Run("ffprobe",["-v","error",..InputOptions,"-show_streams","-show_format","-of","json",file],ct);
        using var doc = JsonDocument.Parse(bytes);
        var streams = doc.RootElement.Get("streams").EnumerateArray().ToArray();
        var format = doc.RootElement.Get("format");
        var v = streams.FirstOrDefault(s => s.S("codec_type") == "video" && s.Get("disposition").N("attached_pic") == 0);
        if (v.ValueKind == JsonValueKind.Undefined) throw new Problem("no_video");
        var audio = streams.Where(s => s.S("codec_type") == "audio").ToArray();
        var origin = Ms(format.S("start_time",v.S("start_time")));
        var duration = Ms(format.S("duration",v.S("duration")));
        if (duration <= 0) throw new Problem("no_duration");
        var side = v.Get("side_data_list");
        int rotation = side.ValueKind == JsonValueKind.Array ? side.EnumerateArray().FirstOrDefault().N("rotation",0,-360,360) : 0;
        var gpmd = streams.FirstOrDefault(s => s.S("codec_tag_string").Equals("gpmd",StringComparison.OrdinalIgnoreCase));
        return new(duration,origin,Ms(v.S("start_time"))-origin,v.S("time_base"),v.S("avg_frame_rate"),
            v.S("r_frame_rate"),v.N("width"),v.N("height"),v.S("sample_aspect_ratio"),rotation,audio.Length,
            Math.Max(0,Array.FindIndex(audio,s => s.Get("disposition").N("default") == 1)),
            audio.Select(s => Ms(s.S("start_time"))-origin).ToArray(),v.S("color_transfer"),v.S("color_primaries"),
            v.S("color_space"),gpmd.N("index",-1),DateTimeOffset.TryParse(format.Get("tags").S("creation_time"),out var time) ? time : null);
    }
    private string Version(Project p, Source s) => Hash($"v5/{p.Owner}/{s.RootHash}/{s.Camera}/{s.SourceId}/{VersionOf(PathFor(p,s))}");
    private async Task<int[]> PresentationTimes(string path,Media m,CancellationToken ct)
    {
        // Demux in decode order, sort by presentation timestamp for B frames and VFR.
        var times = new List<int>();
        await Run("ffprobe",["-v","error",..InputOptions,"-select_streams","V:0","-show_packets",
            "-show_entries","packet=pts_time","-of","csv=p=0",path],ct,async stream =>
        {
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                string field = line.Split(',')[0];
                if (!double.IsFinite(Number(field,double.NaN))) continue;
                int t = Ms(field)-m.Origin;
                if (t >= 0 && t < m.Duration) times.Add(t);
                if (times.Count > 4000000) throw new Problem("pts_limit");
            }
        });
        times.Sort();
        return [..times];
    }
    private async Task<Media> Metadata(Project p, Source s, CancellationToken ct)
    {
        var key = Data("probe-" + Version(p,s) + ".json");
        if (File.Exists(key)) return Read<Media>(key);
        var media = await Probe(PathFor(p,s),ct);
        Save(key,media);
        return media;
    }
    private static string[] Companions(string path,string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var alternate = System.Text.RegularExpressions.Regex.IsMatch(stem,@"\AG[HX]\d{6}\z",System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            ? "GL"+stem[2..] : stem;
        return Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*"+extension)
            .Where(x => Path.GetExtension(x).Equals(extension,StringComparison.OrdinalIgnoreCase) &&
                (Path.GetFileNameWithoutExtension(x).Equals(stem,StringComparison.OrdinalIgnoreCase) ||
                 Path.GetFileNameWithoutExtension(x).Equals(alternate,StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
    }
    internal async Task<(string Path,string Warning)> Proxy(string path, Media original, CancellationToken ct)
    {
        var candidates = Companions(path,".lrv");
        if (candidates.Length != 1) return (path, candidates.Length == 0 ? "" : "ambiguous_proxy");
        try
        {
            var proxy = await Probe(Safe(candidates[0]),ct);
            if (Math.Abs(proxy.Duration-original.Duration) > 120 || Math.Abs(proxy.VideoStart-original.VideoStart) > 80 ||
                proxy.Rotation != original.Rotation) return (path,"invalid_proxy");
            // MP4 dates may have been corrected independently. Verify the actual timeline.
            foreach (int time in new[] {original.Duration/4,original.Duration/4*3})
            {
                var reference = await Frame(path,time,48,36,ct);
                var sample = await Frame(candidates[0],time,48,36,ct);
                if (reference.Bytes.Length == 0 || sample.Bytes.Length != reference.Bytes.Length ||
                    reference.Bytes.Zip(sample.Bytes,(x,y) => Math.Abs(x-y)).Average() > 36)
                    return (path,"different_proxy");
            }
            return (candidates[0],"");
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return (path,"invalid_proxy");
    }
}
