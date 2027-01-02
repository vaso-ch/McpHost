namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    internal sealed record Fix(double Time,double Lat,double Lon,double Speed,double? Height,int Run);
    internal sealed record Leg(string Kind,double FromMs,double ToMs,double DistanceM,double? DeltaM,double MaxKmh,int Run);
    internal sealed record Route(Fix[] Points,Leg[] Segments,double? DistanceM,double? MovingKmh,double? AscentM,double? DescentM)
    {
        public Fix? Peak { get; init; }
        public object Stats => new {
            DistanceM, moving_average_kmh = MovingKmh, moving_threshold_kmh = 3,
            start_alt_m = Points.FirstOrDefault()?.Height, finish_alt_m = Points.LastOrDefault()?.Height,
            delta_m = Points.LastOrDefault()?.Height-Points.FirstOrDefault()?.Height,
            altitude_range_m = Points.Max(x=>x.Height)-Points.Min(x=>x.Height), AscentM,DescentM,
            runs = Points.LastOrDefault()?.Run ?? 0, distance_method = "time integral of GPS speed within continuous fixes"
        };
        public Fix? At(double time)
        {
            int i = Array.BinarySearch(Points,new Fix(time,0,0,0,null,0),ByTime);
            if (i>=0) return Points[i];
            i=~i;
            if (i==0 || i==Points.Length || Points[i].Run!=Points[i-1].Run) return null;
            var a=Points[i-1];
            var b=Points[i];
            double t=(time-a.Time)/(b.Time-a.Time);
            return new(time,a.Lat+(b.Lat-a.Lat)*t,a.Lon+(b.Lon-a.Lon)*t,
                a.Speed+(b.Speed-a.Speed)*t,a.Height+(b.Height-a.Height)*t,a.Run);
        }
        private static readonly IComparer<Fix> ByTime = Comparer<Fix>.Create((a,b)=>a.Time.CompareTo(b.Time));
    }
    internal static Route BuildRoute(IEnumerable<Gpmf.Sample> samples,int smoothing)
    {
        var fixes = new List<Fix>();
        Gpmf.Sample? previous = null;
        int run = 0;
        foreach (var x in samples)
        {
            if (x.Channel!="gps") continue;
            if (x.Reason != null) { previous=null; continue; }
            if (previous==null || x.Time<=previous.Time || x.Time-previous.Time>2000 || x.Datum!=previous.Datum) run++;
            fixes.Add(new(x.Time,x.Fields["lat_deg"]!.Value,x.Fields["lon_deg"]!.Value,
                x.Fields["speed_kmh"]!.Value,x.Fields["alt_m"],run));
            previous=x;
        }
        var points = fixes.ToArray();
        var intervals = new List<Leg>();
        double distance=0,moving=0,movingMs=0,up=0,down=0;
        bool altitude=false;
        int left=0,right=0,count=0;
        double speeds=0,heights=0;
        // Centered rolling mean. A missing altitude remains missing at its sample time.
        for (int i=0;smoothing>0 && i<points.Length;i++)
        {
            var p=fixes[i];
            while (right<points.Length && fixes[right].Run==p.Run && fixes[right].Time<=p.Time+smoothing/2d)
            {
                var q=fixes[right++];
                speeds+=q.Speed;
                if (q.Height is double h) { count++; heights+=h; }
            }
            while (left<i && (fixes[left].Run!=p.Run || fixes[left].Time<p.Time-smoothing/2d))
            {
                var q=fixes[left++];
                speeds-=q.Speed;
                if (q.Height is double h) { count--; heights-=h; }
            }
            points[i]=p with { Speed=Math.Max(0,speeds/(right-left)), Height=p.Height==null ? null : heights/count };
        }
        for (int i=1;i<points.Length;i++)
        {
            var a=points[i-1];
            var b=points[i];
            if (a.Run!=b.Run) continue;
            var dt=b.Time-a.Time;
            var speed=(a.Speed+b.Speed)/2;
            double meters=dt*speed/3600;
            distance+=meters;
            if (speed>=3) { moving+=meters; movingMs+=dt; }
            var delta=b.Height-a.Height;
            if (delta is double d) { altitude=true; up+=Math.Max(0,d); down+=Math.Max(0,-d); }
            double? slope=delta*1000/dt;
            string? last=intervals.Count>0 && intervals[^1].Run==a.Run ? intervals[^1].Kind : null;
            string kind=Direction(last,speed,slope);
            intervals.Add(new(kind,a.Time,b.Time,meters,delta,Math.Max(a.Speed,b.Speed),a.Run));
        }
        return new(points,StableSegments(intervals),intervals.Count==0 ? null : distance,movingMs>0 ? moving*3600/movingMs : null,
            altitude ? up : null, altitude ? down : null) { Peak=fixes.MaxBy(x=>x.Speed) };
    }
    internal const int SegmentMinimumMs=3000;

    // Different entry and exit thresholds keep a rider hovering near the boundary
    // from repeatedly switching state. Confirm the new state before moving the boundary.
    private static string Direction(string? last,double speed,double? slope)
    {
        if (speed < (last switch { "stop"=>3.5, null=>3, _=>2.5 })) return "stop";
        if (slope < (last=="downhill" ? -.15 : -.35)) return "downhill";
        if (slope > (last=="uphill" ? .15 : .35)) return "uphill";
        return "moving";
    }
    private static Leg[] StableSegments(List<Leg> intervals)
    {
        var stable=new List<Leg>();
        static Leg Join(Leg a,Leg b) => a with
        {
            ToMs=b.ToMs, DistanceM=a.DistanceM+b.DistanceM, DeltaM=a.DeltaM+b.DeltaM,
            MaxKmh=Math.Max(a.MaxKmh,b.MaxKmh)
        };
        foreach (var run in intervals.GroupBy(x=>x.Run))
        {
            Leg? current=null,pending=null;
            foreach (var interval in run)
            {
                if (current==null) { current=interval; continue; }
                if (pending!=null && pending.Kind!=interval.Kind)
                {
                    current=Join(current,pending);
                    pending=null;
                }
                if (current.Kind==interval.Kind) { current=Join(current,interval); continue; }
                pending=pending==null ? interval : Join(pending,interval);
                if (pending.ToMs-pending.FromMs<SegmentMinimumMs) continue;
                if (current.ToMs-current.FromMs>=SegmentMinimumMs)
                {
                    stable.Add(current);
                    current=pending;
                }
                else current=Join(current,pending) with {Kind=pending.Kind};
                pending=null;
            }
            if (current==null) continue;
            if (pending!=null) current=Join(current,pending);
            if (current.ToMs-current.FromMs>=SegmentMinimumMs) stable.Add(current);
        }
        return [..stable];
    }
}
