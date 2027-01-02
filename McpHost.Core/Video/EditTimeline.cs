using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record MapCard(int SourceCut,int Start,int End,Background? Background);
    private sealed record SpanOnFilm(int Start,int End,int FadeIn,int GapBefore,int ShowFrom,int ShowTo);
    private sealed record Film(int Duration,SpanOnFilm[] Cuts,MapCard[] Maps);
    private sealed record Hud(bool Speed,string Style,int Threshold,int Smoothing,bool Altitude,bool Map,
        bool G,bool Peaks,double MinG,int Before,int After);
    private sealed record Ducking(double Threshold,double Ratio,int Attack,int Release);

    private static double Fraction(JsonElement element,string key,double fallback,double min,double max)
    {
        var input=element.Get(key);
        if (input.ValueKind==JsonValueKind.Undefined) return fallback;
        if (input.ValueKind!=JsonValueKind.Number || !input.TryGetDouble(out double n) || !double.IsFinite(n) || n<min || n>max)
            throw new Problem("invalid_"+key);
        return n;
    }
    private static bool Switch(JsonElement settings,string name)
    {
        var input=settings.Get(name);
        return input.ValueKind switch
        {
            JsonValueKind.Undefined => false,
            JsonValueKind.True or JsonValueKind.False => input.GetBoolean(),
            JsonValueKind.Object => input.B("enabled",true),
            _ => throw new Problem("invalid_"+name)
        };
    }
    private static Hud Instruments(JsonElement o)
    {
        var speed=o.Get("speed");
        var gravity=o.Get("g");
        string style=speed.S("style","both");
        if (style is not ("dial" or "digital" or "both") || speed.S("scope","source")!="source")
            throw new Problem("invalid_speed_style_or_scope");
        string mode=gravity.S("mode","always");
        if (mode is not ("always" or "peaks")) throw new Problem("invalid_g_mode");
        return new(Switch(o,"speed"),style,speed.N("threshold_kmh",o.N("threshold_kmh",50,1,600),1,600),
            speed.N("smoothing_ms",o.N("smoothing_ms",1500,0,30000),0,30000),
            o.B("altitude"),o.B("map"),Switch(o,"g"),mode=="peaks",
            Fraction(gravity,"min_g",2.5,0,100),gravity.N("pre_ms",1500,0,30000),gravity.N("post_ms",1500,0,30000));
    }
    private static Ducking? Duck(JsonElement music)
    {
        if (music.Get("ducking").ValueKind!=JsonValueKind.Undefined && !Switch(music,"ducking")) return null;
        var d=music.Get("ducking");
        return new(Fraction(d,"threshold",.025,.001,1),Fraction(d,"ratio",10,1,20),
            d.N("attack_ms",12,1,2000),d.N("release_ms",480,1,9000));
    }

    // A map at either edge covers footage. Between two cuts it replaces that join's
    // crossfade with a timed still and matching silent samples on the program track.
    private Film Timeline(Project p,JsonElement plan,IReadOnlyList<Cut> cuts,int fade,Background? background)
    {
        if (cuts.Count==0) throw new Problem("invalid_duration");
        var inserts=plan.Get("inserts");
        var byJoin=new Dictionary<int,(int Duration,Background? Background)>();
        if (inserts.ValueKind!=JsonValueKind.Undefined)
        {
            if (inserts.ValueKind!=JsonValueKind.Array) throw new Problem("invalid_inserts");
            foreach (var item in inserts.EnumerateArray())
            {
                if (item.S("type")!="map") throw new Problem("invalid_insert_type");
                var at=item.Get("at");
                int join=item.S("at") switch
                {
                    "start" => 0, "end" => cuts.Count,
                    "after_cut" or "" when at.ValueKind==JsonValueKind.Object => at.N("after_cut",-1,1,cuts.Count-1),
                    "after_cut" or "" => item.N("after_cut",-1,1,cuts.Count-1),
                    _ => -1
                };
                if (join<0 || (join==0 || join==cuts.Count) && item.Get("after_cut").ValueKind!=JsonValueKind.Undefined)
                    throw new Problem("invalid_insert_position");
                int duration=item.N("duration_ms",2500,2000,3000);
                if (!byJoin.TryAdd(join,(duration,BackgroundFor(p,item.Get("background")) ?? background)))
                    throw new Problem("duplicate_map_insert");
            }
        }
        var spans=new SpanOnFilm[cuts.Count];
        var cards=new List<MapCard>();
        int elapsed=0;
        for (int i=0;i<cuts.Count;i++)
        {
            int gap=0;
            if (i>0 && byJoin.TryGetValue(i,out var insert))
            {
                gap=insert.Duration;
                cards.Add(new(i-1,elapsed,elapsed+gap,insert.Background));
            }
            int overlap=i>0 && gap==0 ? fade : 0;
            if (overlap>0 && (cuts[i-1].Duration<2*overlap || cuts[i].Duration<2*overlap))
                throw new Problem("transition_exceeds_half_cut");
            int start=elapsed+gap-overlap;
            if (overlap>0) spans[i-1]=spans[i-1] with { ShowTo=start+overlap/2 };
            elapsed=checked(start+cuts[i].Duration);
            spans[i]=new(start,elapsed,overlap,gap,start+overlap/2,elapsed);
        }
        if (elapsed is <=0 or >180000) throw new Problem("invalid_duration");
        var head=byJoin.GetValueOrDefault(0);
        var tail=byJoin.GetValueOrDefault(cuts.Count);
        int last=elapsed-tail.Duration;
        if (last<head.Duration || cards.Any(c=>c.Start<head.Duration || c.End>last))
            throw new Problem("overlapping_map_inserts");
        if (head.Duration>0) cards.Add(new(0,0,head.Duration,head.Background));
        if (tail.Duration>0) cards.Add(new(cuts.Count-1,last,elapsed,tail.Background));
        for (int i=0;i<spans.Length;i++)
            spans[i]=spans[i] with {ShowFrom=Math.Max(head.Duration,spans[i].ShowFrom),ShowTo=Math.Min(last,spans[i].ShowTo)};
        foreach (var card in cards)
        {
            var ch=Index<Channels>(p,Find(p,cuts[card.SourceCut].SourceId),"channels");
            if (ch?.Coverage.GetValueOrDefault("gps")?.Valid is not >0) throw new Problem("no_gps_fix");
        }
        return new(elapsed,spans,[..cards.OrderBy(c=>c.Start)]);
    }
}
