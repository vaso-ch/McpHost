using System.Globalization;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private record Packet(long Pos,int Size,double Pts,double Duration);
    private record Coverage(int Valid,List<double[]> Ranges);
    private record Channels(List<Packet> Packets, Dictionary<string,Coverage> Coverage,List<Event> Peaks,
        bool Partial, bool ReliableUtc, HashSet<double> RejectedGps, string[] Datums);
    private static IEnumerable<Gpmf.Sample> Decode(FileStream input,Packet packet,Action? damaged = null)
    {
        if (packet.Pos < 0 || packet.Size is <= 0 or > 4194304 || packet.Pos > input.Length-packet.Size)
            throw new InvalidDataException();
        input.Position = packet.Pos;
        var buffer = new byte[packet.Size];
        input.ReadExactly(buffer);
        return Gpmf.Parse(buffer,packet.Pts,packet.Duration,damaged ?? (() => { }));
    }
    internal static bool Implausible(Gpmf.Sample a, Gpmf.Sample b)
    {
        double seconds = (b.Time-a.Time)/1000;
        if (seconds <= 0 || seconds > 2 || a.Reason != null || b.Reason != null) return false;
        double lat = a.Fields["lat_deg"]!.Value, dlat = b.Fields["lat_deg"]!.Value-lat;
        double dlon = Math.IEEERemainder(b.Fields["lon_deg"]!.Value-a.Fields["lon_deg"]!.Value,360)*Math.Cos(lat*Math.PI/180);
        return Math.Sqrt(dlat*dlat+dlon*dlon)*111320 > 20+seconds*150 ||
            Math.Abs(b.Fields["speed_mps"]!.Value-a.Fields["speed_mps"]!.Value) > 15+seconds*45;
    }
    private static Gpmf.Sample Reject(Gpmf.Sample point) => point with
    {
        Reason = "gps_jump", VerticalReason = "gps_jump", Utc = null,
        Fields = point.Fields.ToDictionary(k => k.Key,k => k.Key is "fix" or "dop" ? k.Value : null)
    };
    internal static IEnumerable<Gpmf.Sample> Peaks(Gpmf.Sample[] points,string field)
    {
        // Retain the packet extreme and significant local maxima before any display sampling.
        var largest = points.MaxBy(x => x.Fields[field]);
        var prominence = field switch { "g" => .10, "gyro" => .15, _ => .25 };
        for (int i=0;i<points.Length;i++)
        {
            var point = points[i];
            if (point.Fields[field] is not double v) continue;
            if (point == largest || i>0 && i+1<points.Length &&
                v > points[i-1].Fields[field] && v >= points[i+1].Fields[field] &&
                v - Math.Min(points[i-1].Fields[field]!.Value,points[i+1].Fields[field]!.Value) >= prominence)
                yield return point;
        }
    }
    private async Task Extract(Project p,Source s,Media m,CancellationToken ct)
    {
        string path = PathFor(p,s);
        var key = IndexFile(p,s,"channels");
        var packets = new List<Packet>();
        var coverage = new Dictionary<string,Coverage>();
        var peaks = new List<Event>();
        bool partial = false;
        double? utcOffset = null;
        bool drift = false;
        var rejected = new HashSet<double>();
        var datums = new HashSet<string>();
        Gpmf.Sample? lastGps = null;
        using var input = File.OpenRead(path);
        await Run("ffprobe",["-v","error",..InputOptions,"-select_streams",m.Gpmd.ToString(),
            "-show_packets","-show_entries","packet=pts_time,duration_time,pos,size","-of","compact=p=0",path],ct,async stream =>
        {
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                try
                {
                    var fields = line.Split('|').Select(x => x.Split('=',2)).Where(x => x.Length == 2).ToDictionary(x => x[0],x => x[1]);
                    var packet = new Packet(long.Parse(fields["pos"]),int.Parse(fields["size"]),
                        Number(fields["pts_time"],double.NaN)*1000-m.Origin,Number(fields["duration_time"])*1000);
                    if (!double.IsFinite(packet.Pts) || packet.Duration <= 0 || packet.Pts >= m.Duration) throw new InvalidDataException();
                    if (packets.Count > 0 && Math.Abs(packet.Pts-packets[^1].Pts-packets[^1].Duration)>5) partial = true;
                    var samples = Decode(input,packet,()=>partial = true).Where(x=>x.Time>=0 && x.Time<m.Duration).ToArray();
                    for (int i=0;i<samples.Length;i++)
                    {
                        var sample = samples[i];
                        if (sample.Channel != "gps") continue;
                        datums.Add(sample.Datum ?? "unspecified");
                        if (sample.Reason != null) { lastGps = null; continue; }
                        if (lastGps != null && Implausible(lastGps,sample))
                        {
                            rejected.Add(sample.Time);
                            samples[i] = Reject(sample);
                        }
                        else lastGps = sample;
                    }
                    packets.Add(packet);
                    foreach (var group in samples.GroupBy(x => x.Channel))
                    {
                        var c = coverage.GetValueOrDefault(group.Key) ?? new Coverage(0,[]);
                        var end = Math.Min(m.Duration,packet.Pts+packet.Duration);
                        if (c.Ranges.Count == 0 || packet.Pts-c.Ranges[^1][1] > 5) c.Ranges.Add([Math.Max(0,packet.Pts),end]);
                        else c.Ranges[^1][1] = end;
                        coverage[group.Key] = c with { Valid = c.Valid+group.Count(x => x.Reason == null) };
                        if (group.Key is not ("gps" or "accl" or "gyro")) continue;
                        var (field,kind) = group.Key switch { "gps" => ("speed_kmh","speed"), "accl" => ("g","acceleration"), _ => ("gyro","rotation") };
                        foreach (var peak in Peaks(group.ToArray(),field))
                        if (peak?.Fields[field] is double value)
                        {
                            int t = (int)Math.Round(peak.Time);
                            peaks.Add(Mark(s,t,t+1,kind,"measured",value:value));
                        }
                        foreach (var point in group.Where(x => x.Utc.HasValue))
                        {
                            double offset = point.Utc!.Value.ToUnixTimeMilliseconds()-point.Time;
                            utcOffset ??= offset;
                            if (Math.Abs(offset-utcOffset.Value)>150) drift = true;
                        }
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested) { partial = true; }
            }
        });
        if (packets.Count == 0 || packets[0].Pts > 1000 || packets[^1].Pts+packets[^1].Duration < m.Duration-1000) partial = true;
        if (coverage.Values.Any(c=>c.Ranges.Count>1)) partial = true;
        Save(key,new Channels(packets,coverage,peaks,partial,!partial && !drift && utcOffset.HasValue,rejected,[..datums]));
    }
    private IEnumerable<Gpmf.Sample> Samples(Project p,Source s,Channels ch,int start,int end)
    {
        using var file = File.OpenRead(PathFor(p,s));
        foreach (var packet in ch.Packets.Where(x => x.Pts<end && x.Pts+x.Duration>start))
            foreach (var sample in Decode(file,packet).Where(x => x.Time>=start && x.Time<end).OrderBy(x => x.Time))
                yield return sample.Channel == "gps" && ch.RejectedGps.Contains(sample.Time) ? Reject(sample) : sample;
    }
    private object Telemetry(Project p,JsonElement a)
    {
        int from = a.N("from_ms"), to = a.N("to_ms",int.MaxValue);
        var id = a.S("source_id");
        if (a.S("selection_id") != "")
        {
            var e = GetSelection(p,a.S("selection_id")).Episodes.Single(x => x.EpisodeId == a.S("episode_id"));
            (id,from,to) = (e.SourceId,e.Start,e.End);
        }
        if (from >= to) throw new Problem("empty_range");
        var s = Find(p,id);
        var ch = Index<Channels>(p,s,"channels");
        if (ch == null) return new { state = Index<Media>(p,s,"probe")?.Gpmd < 0 ? "absent" : "pending" };
        string mode = a.S("mode","summary");
        var fields = a.Strings("fields").ToHashSet();
        if (mode == "track") fields.UnionWith(["lat_deg","lon_deg","speed_kmh"]);
        if (fields.Count == 0) fields.UnionWith(["speed_kmh","speed_mps","speed_3d_mps","g","accel","gyro"]);
        if (mode=="summary" && a.Get("fields").ValueKind==JsonValueKind.Undefined)
            fields.UnionWith(["alt_m","gravity_x","gravity_y","gravity_z","camera_q0","camera_q1","camera_q2","camera_q3",
                "image_q0","image_q1","image_q2","image_q3","temperature_c","rms_dbfs","peak_dbfs","wind_meter","wind_enabled","face_count","scene"]);
        int smoothing = a.N("smoothing_ms",mode is "summary" or "segments" ? 1500 : 0,0,30000);
        bool Requested(string k) => fields.Contains(k) || fields.Contains("scene") && k.StartsWith("scene_") ||
            fields.Contains("face") && k.StartsWith("face_");
        var raw = Samples(p,s,ch,from,to);
        var gps = new List<Gpmf.Sample>();
        IEnumerable<Gpmf.Sample> Filtered()
        {
            foreach (var x in raw)
            {
                if (mode=="summary" && x.Channel=="gps") gps.Add(x);
                if (x.Fields.Keys.Any(Requested)) yield return x;
            }
        }
        var points = Filtered();
        var meta = new { from_ms = from,to_ms = Math.Min(to,Index<Media>(p,s,"probe")!.Duration),
            ch.Coverage,ch.Partial,ch.ReliableUtc, ch.Datums, rejected_gps = ch.RejectedGps.Count,
            reference = "WGS84 degrees, camera acceleration includes gravity", smoothing_ms = smoothing, smoothing = smoothing>0 ? "derived centered mean of speed and altitude, extrema raw" : "none",
            time_basis = "packet PTS + sample index × packet duration / repeat",
            units = new { speed_kmh = "km/h", speed_mps = "m/s", accel = "m/s²", gyro = "rad/s", g = "9.80665 m/s²",
                alt_m="m", gravity="unit vector", orientation="quaternion", temperature_c="°C", audio="dBFS", wind_meter="0–100", scene="probability" } };
        if (mode == "segments")
        {
            var route=BuildRoute(raw,smoothing);
            int pos=a.N("cursor"), take=a.N("max_points",50,1,200);
            return new { meta,derived=route.Stats,min_segment_ms=SegmentMinimumMs,segments=route.Segments.Skip(pos).Take(take),
                cursor=route.Segments.Length-pos>take ? (int?)(pos+take) : null };
        }
        if (mode == "summary")
        {
            var summary = new Dictionary<string,(double Min,double MinT,double Max,double MaxT)>();
            foreach (var x in points)
                foreach (var (k,v) in x.Fields)
                    if (Requested(k) && v is double d)
                    {
                        var previous = summary.GetValueOrDefault(k,(d,x.Time,d,x.Time));
                        summary[k] = (Math.Min(d,previous.Item1),d<previous.Item1 ? x.Time : previous.Item2,
                            Math.Max(d,previous.Item3),d>previous.Item3 ? x.Time : previous.Item4);
                    }
            return new { meta, derived=BuildRoute(gps,smoothing).Stats, fields = summary.Select(x => new { field = x.Key, x.Value.Min, min_ms = x.Value.MinT,x.Value.Max,max_ms = x.Value.MaxT }) };
        }
        if (mode is not ("samples" or "track")) throw new Problem("invalid_mode");
        int step = a.N("step_ms",1000), limit = a.N("max_points",50,1,200), cursor = a.N("cursor");
        var smoothed = smoothing==0 ? null : BuildRoute(raw,smoothing);
        var next = new Dictionary<string,double>();
        bool Include(Gpmf.Sample x)
        {
            if (mode == "track" && x.Channel != "gps") return false;
            if (step == 0) return true;
            if (next.TryGetValue(x.Channel,out double t) && x.Time < t) return false;
            next[x.Channel] = from+(Math.Floor((x.Time-from)/step)+1)*step;
            return true;
        }
        var page = points.Where(Include).Skip(cursor).Take(limit+1).ToArray();
        return new { meta, step_ms = step, cursor = page.Length > limit ? (int?)(cursor+limit) : null,
            points = page.Take(limit).Select(x => new { t_ms = x.Time,x.Channel,x.Axes,x.Units,x.Utc,x.Reason,x.VerticalReason,x.Datum,x.Format,
                values = x.Fields.Where(y => Requested(y.Key)).ToDictionary(),
                derived = x.Channel=="gps" && x.Reason==null && smoothed?.At(x.Time) is { } f ?
                    new { speed_kmh=f.Speed,alt_m=f.Height } : null }) };
    }

    internal static (double Scale,double Shift) FitAnchors((int A,int B)[] pairs)
    {
        if (pairs.Length is < 1 or > 2) throw new Problem("need_common_anchor");
        double rate = pairs.Length == 1 ? 1 : (pairs[1].B-pairs[0].B)/(double)(pairs[1].A-pairs[0].A);
        if (!double.IsFinite(rate) || rate is < .98 or > 1.02) throw new Problem("pause_or_clock_drift");
        return (rate,pairs[0].B-pairs[0].A*rate);
    }
}
