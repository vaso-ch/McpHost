using System.Buffers.Binary;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Alignment(string First,string Second,string VersionA,string VersionB,double Scale,double Shift,
        string Basis,int? ErrorMs, int FromMs, int ToMs, double? FitResidualMs);
    internal sealed record ClockFit(double Start,double End,double Rate,double Origin,double Residual);
    internal static IEnumerable<ClockFit> FitClocks(IEnumerable<(double T,double? Utc)> times)
    {
        // Never bridge a missing fix, recording pause or a backward clock jump.
        var run = new List<(double T,double Utc)>();
        ClockFit? Fit()
        {
            if (run.Count<2 || run[^1].T-run[0].T<500) return null;
            double t=run.Average(x=>x.T), u=run.Average(x=>x.Utc);
            double rate=run.Sum(x=>(x.T-t)*(x.Utc-u))/run.Sum(x=>(x.T-t)*(x.T-t));
            double origin=u-t*rate;
            double residual=run.Max(x=>Math.Abs(x.Utc-origin-rate*x.T));
            if (rate is <.98 or >1.02 || residual>150) return null;
            return new(run[0].T,run[^1].T,rate,origin,residual);
        }
        foreach (var (time,utc) in times)
        {
            if (utc==null || run.Count>0 && (time<=run[^1].T || time-run[^1].T>2000 ||
                Math.Abs(utc.Value-run[^1].Utc-(time-run[^1].T))>150))
            {
                if (Fit() is { } clock) yield return clock;
                run.Clear();
            }
            if (utc.HasValue) run.Add((time,utc.Value));
        }
        if (Fit() is { } last) yield return last;
    }

    private async Task<double[]> Envelope(string path,int track,int start,int duration,CancellationToken ct)
    {
        if (duration<3000) throw new Problem("short_audio_overlap");
        var bytes=await Wave(path,track,start,duration,ct);
        var data=bytes.AsSpan(bytes.AsSpan().IndexOf("data"u8)+8);
        var levels=new double[data.Length/320];
        for (int i=0;i<levels.Length;i++)
        {
            double power=0;
            for (int k=0;k<320;k+=2)
            {
                int sample=BinaryPrimitives.ReadInt16LittleEndian(data[(320*i+k)..]);
                power+=sample*sample;
            }
            levels[i]=Math.Log(1+power/160);
        }
        return levels;
    }
    internal static int AudioOffset(double[] a,double[] b,int initial,double scale)
    {
        // Local normalized cross-correlation of 10 ms RMS windows. Discard flat and repeated peaks.
        var candidates=new List<(int Lag,double Correlation)>();
        for (int lag=initial-1000;lag<=initial+1000;lag++)
        {
            int n=0;
            double x=0,y=0,xx=0,yy=0,xy=0;
            for (int i=0;i<a.Length;i++)
            {
                int j=(int)Math.Round(i*scale)+lag;
                if (j<0 || j>=b.Length) continue;
                x+=a[i]; y+=b[j]; xx+=a[i]*a[i]; yy+=b[j]*b[j]; xy+=a[i]*b[j]; n++;
            }
            if (n<300 || n<a.Length/2) continue;
            double vx=xx-x*x/n,vy=yy-y*y/n;
            if (vx<n*.015 || vy<n*.015) continue;
            candidates.Add((lag,(xy-x*y/n)/Math.Sqrt(vx*vy)));
        }
        var best=candidates.OrderByDescending(x=>x.Correlation).FirstOrDefault();
        if (best.Correlation<.65 || candidates.Any(x=>Math.Abs(x.Lag-best.Lag)>5 && x.Correlation>best.Correlation-.08))
            throw new Problem("ambiguous_audio");
        return best.Lag*10;
    }

    private async Task<(List<Tile> Tiles,Alignment Mapping)> Sync(Project p,JsonElement a,CancellationToken ct)
    {
        var first=Find(p,a.S("source_id"));
        var second=Find(p,a.S("other_id"));
        if (first==second) throw new Problem("same_source");
        var m1=await Metadata(p,first,ct);
        var m2=await Metadata(p,second,ct);
        int start=a.N("start_ms"),step=a.N("step_ms",500,1),end=checked(start+3*step);
        int from=0,to=m1.Duration;
        bool refine=a.B("refine_audio"), manual=a.Get("anchors").ValueKind==JsonValueKind.Array;
        double rate=1,shift=0;
        double? residual=null;
        string basis="";
        int? error=null;
        if (manual)
        {
            (rate,shift)=FitAnchors(a.Get("anchors").EnumerateArray().Select(x=>
            {
                int left=x.N("a_ms",-1,0,m1.Duration-1),right=x.N("b_ms",-1,0,m2.Duration-1);
                if (left<0 || right<0) throw new Problem("missing_anchor");
                return (left,right);
            }).ToArray());
            basis="manual";
            if (a.Get("error_ms").ValueKind!=JsonValueKind.Undefined) error=a.N("error_ms",0,1,5000);
        }
        else
        {
            IEnumerable<ClockFit> Clocks(Source s)
            {
                var ch=Index<Channels>(p,s,"channels");
                if (ch==null || !ch.Coverage.ContainsKey("gps")) return [];
                return FitClocks(Samples(p,s,ch,0,int.MaxValue).Where(x=>x.Channel=="gps").Select(x=>
                {
                    ct.ThrowIfCancellationRequested();
                    return (x.Time,(double?)x.Utc?.ToUnixTimeMilliseconds());
                }));
            }
            var left=Clocks(first).FirstOrDefault(x=>x.Start<=start && x.End>=end);
            if (left!=null)
            {
                var possible=Clocks(second).Where(x=>x.Start*x.Rate+x.Origin<=start*left.Rate+left.Origin &&
                    x.End*x.Rate+x.Origin>=end*left.Rate+left.Origin).Take(2).ToArray();
                if (possible.Length==1)
                {
                    var right=possible[0];
                    rate=left.Rate/right.Rate;
                    shift=(left.Origin-right.Origin)/right.Rate;
                    if (rate is <.98 or >1.02) throw new Problem("pause_or_clock_drift");
                    from=(int)Math.Ceiling(Math.Max(left.Start,(right.Start-shift)/rate));
                    to=(int)Math.Floor(Math.Min(left.End,(right.End-shift)/rate));
                    residual=left.Residual+right.Residual;
                    basis="gps_utc";
                }
            }
            if (basis=="" && !refine) throw new Problem("need_common_anchor");
        }
        if (refine)
        {
            if (m1.AudioStreams==0 || m2.AudioStreams==0) throw new Problem("no_audio");
            int length=Math.Min(15000,to-start);
            int expected=checked((int)Math.Round(start*rate+shift));
            int origin=Math.Max(0,expected-10000);
            var left=await Envelope(PathFor(p,first),m1.DefaultAudio,start,length,ct);
            var right=await Envelope(PathFor(p,second),m2.DefaultAudio,origin,Math.Min(length+20000,m2.Duration-origin),ct);
            shift=origin+AudioOffset(left,right,(expected-origin)/10,rate)-start*rate;
            from=start;
            to=start+length;
            basis=basis=="" ? "audio" : basis+"+audio";
            error=null;
        }
        var tiles=new List<Tile>();
        for (int i=0;i<4;i++)
        {
            int t=start+i*step;
            int b=checked((int)Math.Round(t*rate+shift));
            if (t<from || t>to || t>=m1.Duration || b<0 || b>=m2.Duration) throw new Problem("no_overlap");
            tiles.Add(new(first,t,"A-est",0,i));
            tiles.Add(new(second,b,"B-est",b-t,4+i));
        }
        return (tiles,new(first.SourceId,second.SourceId,Version(p,first),Version(p,second),rate,shift,basis,error,from,to,residual));
    }
}
