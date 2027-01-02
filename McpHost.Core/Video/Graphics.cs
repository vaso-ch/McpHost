using System.Globalization;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    // A fixed, local libass script. No supplied text is interpreted as markup or a filter.
    private sealed class Graphics(int width,int height)
    {
        private readonly StringBuilder script = new($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {width}
            PlayResY: {height}
            WrapStyle: 2
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Main,Arial,26,&H00FFFFFF,&H00FFFFFF,&H00100D08,&H00100D08,-1,0,0,0,100,100,0,0,1,1,0,7,0,0,0,1
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text

            """);
        public int Start, End=1000;
        public string Fade="";
        private static string Stamp(int ms)=>TimeSpan.FromMilliseconds(ms).ToString(@"h\:mm\:ss\.ff",CultureInfo.InvariantCulture);
        private void Draw(int x,int y,string color,string options,string body,int layer)
        {
            if (End<=Start) return;
            string bgr=color[4..6]+color[2..4]+color[..2];
            script.AppendLine($@"Dialogue: {layer},{Stamp(Start)},{Stamp(End)},Main,,0,0,0,,{{\pos({x},{y})\c&H{bgr}&{options}{Fade}}}{body}");
        }
        public void Text(int x,int y,int size,string text,string color="FFFFFF",int anchor=7)
        {
            if (text.Any(c=>char.IsControl(c) || c is '\\' or '{' or '}')) throw new Problem("invalid_title");
            Draw(x,y,color,$@"\fs{size}\an{anchor}",text,5);
        }
        public void Box(int x,int y,int w,int h,string color="101E32",int layer=0,string alpha="20") =>
            Draw(x,y,color,$@"\p1\bord0\alpha&H{alpha}&",$"m 0 0 l {w} 0 {w} {h} 0 {h}",layer);
        public void Dot((int X,int Y) a,int r,string color)
        {
            Draw(a.X-r,a.Y-r,color,@"\p1\bord1",$"m {r} 0 b {2*r} 0 {2*r} {2*r} {r} {2*r} 0 {2*r} 0 0 {r} 0",4);
        }
        public void Line((int X,int Y) a,(int X,int Y) b,int r,string color,int layer=2)
        {
            int x=Math.Min(a.X,b.X)-r,y=Math.Min(a.Y,b.Y)-r;
            int ax=a.X-x,ay=a.Y-y,bx=b.X-x,by=b.Y-y;
            bool horizontal=Math.Abs(ax-bx)>=Math.Abs(ay-by);
            int dx=horizontal ? 0 : r,dy=horizontal ? r : 0;
            if (ax==bx && ay==by) return;
            Draw(x,y,color,@"\p1\bord0",$"m {ax-dx} {ay-dy} l {ax+dx} {ay+dy} {bx+dx} {by+dy} {bx-dx} {by-dy}",layer);
        }
        public void Needle(int cx,int cy,double angle,string color)
        {
            double dx=Math.Cos(angle),dy=Math.Sin(angle);
            string V(double radius,double offset)=>$"{(int)Math.Round(100+dx*radius-dy*offset)} {(int)Math.Round(100+dy*radius+dx*offset)}";
            Draw(cx-100,cy-100,color,@"\p1\bord0",$"m {V(-7,-4)} l {V(90,0)} {V(-7,4)}",3);
            Dot((cx,cy),6,color);
        }
        public override string ToString()=>script.ToString();
    }

    private sealed record Background(string File,double West,double East,double North,double South);
    private Background? BackgroundFor(Project p,JsonElement b)
    {
        if (b.ValueKind==JsonValueKind.Undefined) return null;
        if (!b.B("allow_background")) throw new Problem("explicit_map_permission_required");
        var file=Resolve(p.Owner,b.S("root_id"),b.S("file"));
        if (!File.Exists(file) || Path.GetExtension(file).ToLowerInvariant()!=".png" || new FileInfo(file).Length>16000000)
            throw new Problem("local_png_required");
        double Bound(string name,double max) => b.Get(name) is { ValueKind: JsonValueKind.Number } number &&
            Math.Abs(number.GetDouble())<=max ? number.GetDouble() : throw new Problem("invalid_map_bounds");
        var map=new Background(file,Bound("west",180),Bound("east",180),Bound("north",90),Bound("south",90));
        if (map.South>=map.North || map.West>=map.East) throw new Problem("invalid_map_bounds");
        return map;
    }

    private static string SpeedColor(double v,double max)
    {
        string[] ramp=["4296FF","14C8F4","2EDFA5","95DE65","FDE34F","FFB43A","FF713C","FF4658"];
        return ramp[Math.Clamp((int)(v/Math.Max(1,max)*ramp.Length),0,ramp.Length-1)];
    }
    private static Func<Fix,(int X,int Y)> Track(Graphics g,Route route,int x,int y,int w,int h,Background? bg,bool mini)
    {
        var points=route.Points;
        if (points.Length==0) throw new Problem("no_gps_fix");
        double left=points.Min(z=>z.Lon),right=points.Max(z=>z.Lon),top=points.Max(z=>z.Lat),bottom=points.Min(z=>z.Lat);
        double cos=Math.Cos((top+bottom)*Math.PI/360);
        double zoom=Math.Min((w-20)/Math.Max(1e-8,(right-left)*cos),(h-20)/Math.Max(1e-8,top-bottom));
        if (bg!=null && (left<bg.West || right>bg.East || top>bg.North || bottom<bg.South)) throw new Problem("outside_map_bounds");
        (int X,int Y) ProjectPoint(Fix f) => bg!=null ?
            (x+(int)(w*(f.Lon-bg.West)/(bg.East-bg.West)),y+(int)(h*(bg.North-f.Lat)/(bg.North-bg.South))) :
            (x+w/2+(int)((f.Lon-(left+right)/2)*cos*zoom),y+h/2+(int)(((top+bottom)/2-f.Lat)*zoom));
        double max=points.Max(z=>z.Speed);
        var prev=points[0];
        for (int i=1;i<points.Length;i++)
        {
            var p=points[i];
            if (p.Run!=prev.Run) { prev=p; continue; }
            if (i<points.Length-1 && points[i+1].Run==p.Run && i%Math.Max(1,points.Length/(mini ? 250 : 1500))!=0) continue;
            var a=ProjectPoint(prev);
            var b=ProjectPoint(p);
            g.Line(a,b,mini?3:6,"0C182B",1);
            g.Line(a,b,mini?2:4,mini?"54EBDC":SpeedColor(p.Speed,max));
            prev=p;
        }
        g.Dot(ProjectPoint(points[0]),mini?4:8,"25E49E");
        g.Dot(ProjectPoint(points[^1]),mini?4:8,"FF5366");
        return ProjectPoint;
    }

    private static void Profile(Graphics g,Route route,int x,int y,int w,int h,bool speed,int layer=2)
    {
        var pts=route.Points;
        if (pts.Length<2) return;
        double? Value(Fix f) => speed ? f.Speed : f.Height;
        double min=speed ? 0 : pts.Min(Value) ?? 0,max=pts.Max(Value) ?? 0;
        (int,int) XY(Fix f) => (x+(int)(w*(f.Time-pts[0].Time)/Math.Max(1,pts[^1].Time-pts[0].Time)),
            y+h-(int)(h*(Value(f)!.Value-min)/Math.Max(1,max-min)));
        Fix? prev=null;
        for (int i=0;i<pts.Length;i++)
        {
            var p=pts[i];
            if (Value(p)==null) { prev=null; continue; }
            if (prev!=null && prev.Run==p.Run)
            {
                if (i<pts.Length-1 && pts[i+1].Run==p.Run && i%Math.Max(1,pts.Length/w)!=0) continue;
                g.Line(XY(prev),XY(p),2,speed ? "FFC647" : "4BDDCB",layer);
            }
            prev=p;
        }
    }
    private static string Display(double? v,string format="0")=>v?.ToString(format,CultureInfo.InvariantCulture) ?? "—";
    private async Task<Sheet> Illustration(Project p,string name,JsonElement a,CancellationToken ct)
    {
        var s=Find(p,a.S("source_id"));
        var m=await Metadata(p,s,ct);
        var id=Hash("illustration1"+p.ProjectId+Version(p,s)+name+a.GetRawText()+
            (a.Get("background").ValueKind==JsonValueKind.Object ? VersionOf(BackgroundFor(p,a.Get("background"))!.File) : ""));
        bool map=name=="video_map";
        var file="sheet-"+id+(map ? ".png" : ".jpg");
        int[] times=[];
        byte[] image;
        if (!map)
        {
            int best=Index<Analysis>(p,s,"analysis")?.Frames.MaxBy(f=>Score(f,"balanced"))?.T ?? m.Duration/2;
            var frame=await Frame(PathFor(p,s),a.N("t_ms",best,0,m.Duration-1),1280,720,ct);
            if (frame.Bytes.Length==0) throw new Problem("no_frames");
            image=await Jpeg(frame.Bytes,1280,720,ct);
            times=[frame.Time];
        }
        else
        {
            var ch=Index<Channels>(p,s,"channels") ?? throw new Problem(m.Gpmd<0 ? "no_gps" : "scan_required");
            var route=BuildRoute(Samples(p,s,ch,a.N("from_ms"),a.N("to_ms",m.Duration)),a.N("smoothing_ms",1500,0,30000));
            var bg=BackgroundFor(p,a.Get("background"));
            var g=new Graphics(1280,900);
            if (bg==null)
            {
                g.Box(0,0,1280,900,"152A3C",0,"00");
                for (int i=0;i<1280;i+=60) g.Box(i,0,1,900,"284059");
                for (int i=0;i<900;i+=60) g.Box(0,i,1280,1,"284059");
            }
            var project=Track(g,route,64,125,1152,434,bg,false);
            var pts=route.Points;
            var peak=pts.MaxBy(f=>f.Speed)!;
            var high=project(peak);
            g.Dot(high,9,"FFC647");
            g.Box(0,0,1280,99);
            g.Text(30,13,34,$"GPS     /     {Display(route.DistanceM/1000,"0.00")} км     ·     {Display(route.MovingKmh,"0.0")} км/ч в движении");
            g.Text(30,57,23,$"Старт   {Display(pts[0].Height)} м       Финиш   {Display(pts[^1].Height)} м       Набор   {Display(route.AscentM)} м       Сброс   {Display(route.DescentM)} м");
            int labelX=Math.Clamp(high.X,168,1112);
            g.Box(labelX-149,high.Y-49,298,35,"0B192B",4,"14");
            g.Text(labelX,high.Y-19,24,$"MAX   {Display(peak.Speed,"0.0")} км/ч   /   {Clock(peak.Time)}","FFFFFF",2);
            for (int i=0;i<8;i++) g.Box(952+i*36,26,36,10,SpeedColor(i,8),3,"00");
            g.Text(952,40,20,"0");
            g.Text(1240,40,20,Display(peak.Speed)+" км/ч","FFFFFF",9);
            g.Box(0,590,1280,310,"101C2C",1,"00");
            g.Start=0;
            g.Text(26,606,24,"Скорость, км/ч","FFC647");
            g.Text(26,640,30,Display(peak.Speed,"0.0"),"FFC647");
            g.Text(26,740,24,"Высота, м","4BDDCB");
            g.Text(26,775,26,Display(pts.Min(z=>z.Height))+" – "+Display(pts.Max(z=>z.Height)),"4BDDCB");
            string Axis(double t)=>pts[^1].Time-pts[0].Time<10000 ? Display(t/1000,"0.0")+" с" : Clock(t);
            for (int i=0;i<=5;i++)
            {
                g.Box(210+i*202,614,1,230,"38526B",1);
                g.Text(210+i*202,858,21,Axis(pts[0].Time+i*(pts[^1].Time-pts[0].Time)/5),"C3D8E7",8);
            }
            Profile(g,route,210,620,1010,90,true);
            Profile(g,route,210,750,1010,90,false);
            var script="map-"+id+".ass";
            try
            {
                await File.WriteAllTextAsync(Data(script),g.ToString(),ct);
                string[] input=bg==null ? ["-f","rawvideo","-pixel_format","rgb24","-video_size","1280x900","-i","pipe:0"] :
                    ["-f","png_pipe","-i",bg.File];
                string baseFilter=bg==null ? "" : "scale=1152:434,pad=1280:900:64:125,";
                image=await Ffmpeg([..input,"-vf",baseFilter+"ass="+script,"-frames:v","1","-threads:v","1",
                    "-c:v","png","-f","image2pipe","pipe:1"],ct,stdin:bg==null ? new byte[1280*900*3] : null);
            }
            finally { File.Delete(Data(script)); }
        }
        lock (gate)
        {
            if (!File.Exists(Data(file))) File.WriteAllBytes(Data(file),image);
            PruneSheets();
        }
        return new(p.ProjectId,id,file,1280,map ? 900 : 720,1,times,null);
    }
    private static string Clock(double t) => $"{(int)(t/60000)}:{(int)(t/1000)%60:00}";
}
