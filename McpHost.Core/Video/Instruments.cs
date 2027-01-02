namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    internal static int SpeedScale(double? maximum) =>
        maximum is >100 ? (int)Math.Ceiling(maximum.Value/10)*10 : 100;

    private static void SpeedPanel(Graphics g,Hud hud,int h,double? maximum,bool valid,bool hot)
    {
        string ink=valid ? hot ? "FF9663" : "60E0CE" : "8897A6";
        bool digital=hud.Style=="digital";
        g.Box(22,h-(digital ? 126 : 212),250,digital ? 104 : 190,"091929",0,"24");
        g.Box(22,h-26,250,4,ink);
        g.Text(147,h-47,20,"MAX   "+Display(maximum,"0.0")+" км/ч",valid ? "A9D7E2" : "A7B2C1",5);
        if (digital) return;
        int scale=SpeedScale(maximum);
        (int,int) Point(int i,int radius)
        {
            double theta=Math.PI*(1+i/40d);
            return (147+(int)Math.Round(radius*Math.Cos(theta)),h-86+(int)Math.Round(radius*Math.Sin(theta)));
        }
        for (int i=0;i<=40;i++)
        {
            string color=valid && i*scale>hud.Threshold*40 ? "FF9363" : ink;
            g.Line(Point(i,100),Point(i,i%5==0 ? 85 : 93),i%5==0 ? 2 : 1,color);
            if (i<40) g.Line(Point(i,105),Point(i+1,105),2,color);
        }
        for (int i=0;i<=40;i+=10)
        {
            var (x,y)=Point(i,73);
            g.Text(x,y,16,Display(i*scale/40d,"0.#"),valid ? "EAF5FF" : "9CAABA",5);
        }
    }

    private static void SpeedReading(Graphics g,Hud hud,int h,double? speed,double? maximum)
    {
        bool hot=speed>hud.Threshold;
        string color=speed==null ? "9CAABA" : hot ? "FF9663" : "F4FAFF";
        if (hud.Style!="digital")
            g.Needle(147,h-86,Math.PI*(1+Math.Clamp((speed ?? 0)/SpeedScale(maximum),0,1)),
                speed==null ? "8997A5" : hot ? "FF6E45" : "61EFCD");
        int size=hud.Style switch { "digital"=>44, "dial"=>22, _=>30 };
        string value=Display(speed,hud.Style=="dial" ? "0" : "0.0");
        g.Text(147,h-(hud.Style=="digital" ? 89 : 68),size,value+" км/ч",color,5);
    }

    internal sealed record Impact(int Time,double G,int From,int To);
    internal static Impact[] Impacts(IEnumerable<(double Time,double G)> samples,int before,int after,double minimum)
    {
        var peaks=new List<Impact>();
        // Inspect raw samples before conversion to the video frame rate. A spike can be
        // much shorter than one frame. Keep the strongest value of each excursion.
        (double Time,double G)? strongest=null;
        void Finish()
        {
            if (strongest is not { } p) return;
            int t=(int)Math.Round(p.Time);
            peaks.Add(new(t,p.G,t-before,t+Math.Max(40,after)));
            strongest=null;
        }
        foreach (var point in samples)
        {
            if (point.G<=minimum) Finish();
            else if (strongest==null || point.G>strongest.Value.G) strongest=point;
        }
        Finish();
        return [..peaks];
    }

    private static void LoadPanel(Graphics g,Hud hud,int h,Cut cut,SpanOnFilm span,Gpmf.Sample[] samples)
    {
        var impacts=hud.Peaks ? Impacts(samples.Select(x=>((x.Time-cut.Start)*100/cut.Speed,
            x.Fields["g"]!.Value)),hud.Before,hud.After,hud.MinG) : [];
        int index=0,active=0;
        for (int ms=span.ShowFrom;ms<span.ShowTo;ms+=40)
        {
            int local=ms-span.Start;
            double sourceTime=cut.Start+local*cut.Speed/100d;
            while (index+1<samples.Length && samples[index+1].Time<=sourceTime) index++;
            double? value=index<samples.Length && Math.Abs(samples[index].Time-sourceTime)<150
                ? samples[index].Fields["g"] : null;
            bool red=false;
            double opacity=1;
            if (hud.Peaks)
            {
                while (active<impacts.Length && impacts[active].To<=local) active++;
                if (active>=impacts.Length || impacts[active].From>local) continue;
                var first=impacts[active];
                var last=first;
                var peak=first;
                for (int i=active+1;i<impacts.Length && impacts[i].From<=local;i++)
                {
                    last=impacts[i];
                    if (Math.Abs(last.Time-local)<Math.Abs(peak.Time-local)) peak=last;
                }
                red=local>=peak.Time-50 && local<peak.Time+220;
                if (red) value=peak.G;
                double fadeIn=hud.Before==0 ? 1 : (local-first.From)/(double)Math.Min(300,hud.Before);
                double fadeOut=hud.After==0 ? 1 : (last.To-local)/(double)Math.Min(300,hud.After);
                opacity=Math.Clamp(Math.Min(fadeIn,fadeOut),0,1);
                if (red && Math.Abs(local-peak.Time)<50) opacity=1;
            }
            g.Start=ms;
            g.End=Math.Min(span.ShowTo,ms+40);
            g.Box(514,h-126,156,104,"0A1928",0,((int)(255-220*opacity)).ToString("X2"));
            g.Fade=$@"\alpha&H{(int)(255*(1-opacity)):X2}&";
            g.Text(592,h-74,42,Display(value,"0.0")+" g",red ? "FF4848" : "FFE6A9",5);
            g.Fade="";
        }
    }
}
