using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Effects(string Transition,string? Music,int Volume,Ducking? Duck,bool Vertical,Background? Background,
        Hud Hud,Film Film,Picture[] Images);
    private Effects Options(Project p,JsonElement plan, IReadOnlyList<Cut> cuts)
    {
        var transition=plan.Get("transition");
        var type=transition.S("type","none");
        if (type is not ("none" or "crossfade" or "fadeblack")) throw new Problem("invalid_transition");
        int fade=type=="none" ? 0 : transition.N("duration_ms",500,80,5000);
        if (fade>0 && cuts.Count<2) throw new Problem("transition_exceeds_half_cut");
        var music=plan.Get("music");
        string? audio=null;
        if (music.ValueKind!=JsonValueKind.Undefined)
        {
            audio=Resolve(p.Owner,music.S("root_id"),music.S("file"));
            if (!File.Exists(audio) || Path.GetExtension(audio).ToLowerInvariant() is not (".wav" or ".m4a" or ".mp3" or ".flac" or ".ogg" or ".aac"))
                throw new Problem("local_audio_required");
        }
        if (plan.S("format","16:9") is not ("16:9" or "9:16")) throw new Problem("invalid_format");
        var o=plan.Get("overlays");
        if (o.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
            o.ValueKind==JsonValueKind.Object && o.EnumerateObject().Any(v=>v.Name is not
                ("speed" or "altitude" or "g" or "map" or "background" or "threshold_kmh" or "smoothing_ms" or "titles")))
            throw new Problem("invalid_overlays");
        var hud=Instruments(o);
        var background=BackgroundFor(p,o.Get("background"));
        var film=Timeline(p,plan,cuts,fade,background);
        if (background!=null && !hud.Map && film.Maps.Length==0) throw new Problem("map_required");
        var titles=o.Get("titles");
        if (titles.ValueKind!=JsonValueKind.Undefined)
        {
            if (titles.ValueKind!=JsonValueKind.Array || titles.GetArrayLength()>50) throw new Problem("invalid_titles");
            foreach (var t in titles.EnumerateArray())
                if (t.S("text").Length is 0 or >120 || t.S("text").Any(c=>char.IsControl(c) || c is '\\' or '{' or '}') ||
                    t.N("from_ms")>=t.N("to_ms",int.MaxValue)) throw new Problem("invalid_title");
        }
        return new(type,audio,music.N("volume_percent",25,1,100),Duck(music),plan.S("format")=="9:16",background,
            hud,film,Pictures(p,plan,film.Duration));
    }

    private static JsonElement PortablePlan(JsonElement plan,string project,string selection,Portable[]? episodes=null)
    {
        var node=JsonNode.Parse(plan.GetRawText())!.AsObject();
        node["project_id"]=project;
        node["selection_id"]=selection;
        if (episodes==null) node.Remove("episodes");
        else node["episodes"]=JsonSerializer.SerializeToNode(episodes,Json);
        return JsonSerializer.SerializeToElement(node,Json);
    }

    private static string MapBackgrounds(Effects effects,string video,int w,int h,List<string> args,List<string> filters,ref int extra)
    {
        double scale=Math.Min(w,h)/720d;
        int Pixel(int n)=>(int)Math.Round(n*scale/2)*2;
        void Add(Background bg,int n,bool full,string when)
        {
            args.AddRange([..InputOptions,"-f","png_pipe","-i",bg.File]);
            string fit=full
                ? $"scale={w-Pixel(96)}:{h-Pixel(304)},pad={w}:{h}:{Pixel(48)}:{Pixel(100)}"
                : $"scale={Pixel(204)}:{Pixel(178)}";
            string pos=full ? "0:0" : $"{w-Pixel(228)}:{Pixel(24)}";
            filters.Add($"[{n}:v]{fit},setsar=1[base{n}]");
            filters.Add($"[{video}][base{n}]overlay={pos}:enable='{when}'[terrain{n}]");
            video="terrain"+n;
        }
        string During(MapCard card)=>$"gte(t,{Sec(card.Start)})*lt(t,{Sec(card.End)})";
        if (effects.Hud.Map && effects.Background is { } mini)
        {
            string when=effects.Film.Maps.Length==0 ? "1" : "not("+string.Join("+",effects.Film.Maps.Select(During))+")";
            Add(mini,extra++,false,when);
        }
        foreach (var card in effects.Film.Maps)
            if (card.Background is { } bg) Add(bg,extra++,true,During(card));
        return video;
    }

    private string DrawFilm(Project p,Revision edit,Effects effects,bool vertical,CancellationToken ct)
    {
        int w=vertical ? 720 : 1280,h=vertical ? 1280 : 720;
        var g=new Graphics(w,h);
        var hud=effects.Hud;
        var sources=new Dictionary<string,(Channels? Channels,Route Route)>();
        (Channels? Channels,Route Route) ReadTrack(Source s)
        {
            if (sources.TryGetValue(s.SourceId,out var cached)) return cached;
            var index=Index<Channels>(p,s,"channels");
            IEnumerable<Gpmf.Sample> Locations()
            {
                if (index==null || !index.Coverage.ContainsKey("gps")) yield break;
                foreach (var x in Samples(p,s,index,0,int.MaxValue))
                {
                    ct.ThrowIfCancellationRequested();
                    if (x.Channel=="gps") yield return x;
                }
            }
            return sources[s.SourceId]=(index,BuildRoute(Locations(),hud.Smoothing));
        }

        // Only one HUD is composed, after picture transitions. At the midpoint of a
        // dissolve the instrument source switches from the outgoing to the incoming cut.
        for (int i=0;i<edit.Cuts.Length;i++)
        {
            var span=effects.Film.Cuts[i];
            if (span.ShowTo<=span.ShowFrom) continue;
            var cut=edit.Cuts[i];
            var source=Find(p,cut.SourceId);
            if (hud.Speed || hud.Altitude || hud.G || hud.Map)
            {
                var (ch,route)=ReadTrack(source);
                DrawPanels(g,hud,span,cut,route,w,h,effects.Background,ct);
                if (hud.G)
                {
                    var samples=ch==null ? [] : Samples(p,source,ch,cut.Start,cut.End)
                        .Where(x=>x.Channel=="accl" && x.Fields["g"]!=null).ToArray();
                    LoadPanel(g,hud,h,cut,span,samples);
                }
            }
            if (edit.Plan.Get("overlays").Get("titles") is { ValueKind:JsonValueKind.Array } titles)
            foreach (var title in titles.EnumerateArray())
            {
                g.Start=Math.Max(span.ShowFrom,title.N("from_ms"));
                g.End=Math.Min(span.ShowTo,title.N("to_ms",int.MaxValue));
                if (g.End<=g.Start) continue;
                var text=title.S("text");
                int size=Math.Clamp((w-90)*5/4/text.Length,16,52);
                int center=h-258;
                int width=Math.Min(w-48,Math.Max(140,(int)(text.Length*size*.87)+52));
                g.Box((w-width)/2,center-size/2-12,width,size+24,"071322",4,"3C");
                g.Text(w/2,center,size,text,"FFFFFF",5);
            }
        }
        foreach (var map in effects.Film.Maps)
        {
            var route=ReadTrack(Find(p,edit.Cuts[map.SourceCut].SourceId)).Route;
            g.Start=map.Start;
            g.End=map.End;
            DrawCard(g,route,w,h,map.Background);
        }
        return g.ToString();
    }

    private static void DrawPanels(Graphics g,Hud hud,SpanOnFilm span,Cut cut,Route route,int w,int h,
        Background? background,CancellationToken ct)
    {
        g.Start=span.ShowFrom;
        g.End=span.ShowTo;
        if (hud.Altitude)
        {
            g.Box(284,h-126,218,104);
            if (!hud.Map) Profile(g,route,298,h-70,190,36,false);
        }
        Func<Fix,(int X,int Y)>? position=null;
        if (hud.Map)
        {
            if (background==null) g.Box(w-228,24,204,178);
            if (route.Points.Length>0) position=Track(g,route,w-228,24,204,178,background,true);
        }
        if (!hud.Map && !hud.Altitude && !hud.Speed) return;
        double? maximum=route.Peak?.Speed;
        int panelStart=span.ShowFrom;
        (bool Valid,bool Hot)? panel=null;
        void Flush(int end)
        {
            if (!hud.Speed || panel==null) return;
            g.Start=panelStart;
            g.End=end;
            SpeedPanel(g,hud,h,maximum,panel.Value.Valid,panel.Value.Hot);
        }
        for (int ms=span.ShowFrom;ms<span.ShowTo;ms+=40)
        {
            ct.ThrowIfCancellationRequested();
            double sourceTime=cut.Start+(ms-span.Start)*cut.Speed/100d;
            var point=route.At(sourceTime);
            var next=(point!=null,point?.Speed>hud.Threshold);
            if (panel!=next)
            {
                Flush(ms);
                panel=next;
                panelStart=ms;
            }
            g.Start=ms;
            g.End=Math.Min(span.ShowTo,ms+40);
            if (hud.Speed) SpeedReading(g,hud,h,point?.Speed,maximum);
            if (hud.Altitude) g.Text(393,h-(hud.Map ? 74 : 100),34,Display(point?.Height)+" м","FFFFFF",5);
            if (position!=null && point!=null) g.Dot(position(point),7,"FFFFFF");
            else if (hud.Map) g.Text(w-126,113,40,"—","FFFFFF",5);
        }
        Flush(span.ShowTo);
    }

    private static void DrawCard(Graphics g,Route route,int w,int h,Background? bg)
    {
        if (route.Peak==null) throw new Problem("no_gps_fix");
        if (bg==null)
        {
            g.Box(0,0,w,h,"142C3F",0,"00");
            for (int x=0;x<w;x+=50) g.Box(x,0,1,h,"21435A");
            for (int y=0;y<h;y+=50) g.Box(0,y,w,1,"21435A");
        }
        var position=Track(g,route,48,100,w-96,h-304,bg,false);
        var start=route.Points[0];
        var peak=route.Peak;
        var end=route.Points[^1];
        g.Dot(position(peak),9,"FFDE69");
        g.Box(0,0,w,82,"091929",3,"06");
        g.Text(30,12,32,"ПРОФИЛЬ СПУСКА");
        g.Text(32,49,20,$"{Display(route.DistanceM/1000,"0.00")} км   /   сброс {Display(route.DescentM)} м","9BE3D4");
        for (int i=0;i<8;i++) g.Box(w-302+i*34,22,34,10,SpeedColor(i,8),4,"00");
        g.Text(w-302,40,19,"0");
        g.Text(w-30,40,19,Display(peak.Speed,"0.0")+" км/ч","FFFFFF",9);
        g.Box(0,h-184,w,184,"091929",3,"00");
        g.Text(32,h-168,24,"СТАРТ   "+Display(start.Height)+" м","6DEAC4");
        g.Text(w/2,h-168,24,"MAX   "+Display(peak.Speed,"0.0")+" км/ч","FFDE69",8);
        g.Text(w-32,h-168,24,"ФИНИШ   "+Display(end.Height)+" м","FF8C8D",9);
        for (int i=0;i<=4;i++) g.Box(52+i*(w-104)/4,h-124,1,80,"234659",3,"00");
        Profile(g,route,52,h-124,w-104,80,false,4);
        g.Text(32,h-32,18,Clock(start.Time),"9BC4D7");
        g.Text(w/2,h-32,18,"ВЫСОТА, м","9BC4D7",8);
        g.Text(w-32,h-32,18,Clock(end.Time),"9BC4D7",9);
        var used=new List<(int X,int Y)>();
        void Mark(Fix f,string label,string color)
        {
            var (x,y)=position(f);
            int cx=Math.Clamp(x,100,w-100);
            int cy=Math.Clamp(y-30,105,h-207);
            for (int j=0;j<5 && used.Any(v=>Math.Abs(v.X-cx)<162 && Math.Abs(v.Y-cy)<36);j++)
                cy=cy<h-250 ? cy+38 : 106+j*38;
            used.Add((cx,cy));
            g.Box(cx-78,cy-16,156,32,"071322",4,"10");
            g.Text(cx,cy,20,label,color,5);
        }
        Mark(start,"Старт  "+Display(start.Height)+" м","6DEAC4");
        Mark(peak,"MAX  "+Display(peak.Speed,"0.0")+" км/ч","FFDE69");
        Mark(end,"Финиш  "+Display(end.Height)+" м","FF8C8D");
    }
}
