using System.Buffers.Binary;
using System.Text.Json;
using McpHost.Core.Modules;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    private static byte[] Descent()
    {
        // 12 seconds of GPS, fastest point outside the first cut. One 10 ms IMU spike.
        var gps=Enumerable.Range(0,120).SelectMany(i=>Ints(555000000+i*84,372500000+(int)(Math.Sin(i/18d)*1250),
            160000-i*180,i==93 ? 34500 : 15000+i*100,20000)).ToArray();
        var imu=Enumerable.Range(0,1200).SelectMany(i=>Ints(0,0,i==240 ? 42169 : 9807)).ToArray();
        return Block("DEVC",'\0',1,[
            ..Block("STRM",'\0',1,[..Block("GPSF",'l',4,Ints(3)),
                ..Block("SCAL",'l',4,Ints(10000000,10000000,1000,1000,1000)),..Block("GPS5",'l',20,gps)]),
            ..Block("STRM",'\0',1,[..Block("SCAL",'l',4,Ints(1000)),..Block("ACCL",'l',12,imu)])]);
    }

    private async Task<(string Project,string Selection)> SkiProject()
    {
        await TimedTrack(false,Descent(),12);
        var project_id=(await Create()).S("project_id");
        await Job("scan",new {project_id,profile="off"});
        var selection=await Call("select",new {project_id,range=new {from_ms=0,to_ms=6000}});
        return (project_id,selection.S("selection_id"));
    }

    private static void InspectSynthetic(string source,string name)
    {
        if (Environment.GetEnvironmentVariable("MCPHOST_VIDEO_INSPECT_SYNTHETIC") is { Length:>0 } folder)
            File.Copy(source,Path.Combine(folder,name+".mp4"));
    }

    private async Task<byte[]> PixelsAt(string file,string time)
    {
        string outputPath=Path.Combine(root,Guid.NewGuid()+".rgb");
        await Cli("ffmpeg","-v","error","-ss",time,"-i",file,"-frames:v","1","-pix_fmt","rgb24","-f","rawvideo",outputPath);
        return await File.ReadAllBytesAsync(outputPath);
    }

    [Fact]
    public void Montage_segment_hysteresis_peak_windows_and_scale()
    {
        Assert.Equal(100,VideoModule.SpeedScale(null));
        Assert.Equal(100,VideoModule.SpeedScale(99.4));
        Assert.Equal(110,VideoModule.SpeedScale(100.1));
        var impacts=VideoModule.Impacts([(0d,1d),(1500d,2.5),(1599d,3.3),(1600d,4.3),(1601d,1d)],1500,1500,2.5);
        Assert.Equal(new VideoModule.Impact(1600,4.3,100,3100),Assert.Single(impacts));
        var points=Enumerable.Range(0,24).Select(i=>new Gpmf.Sample("gps",i*1000,"WGS84","",new()
        {
            ["lat_deg"]=55,["lon_deg"]=36,["alt_m"]=200-i,
            ["speed_kmh"]=i<5 ? 1 : i<10 ? (i%2==0 ? 3.3 : 2.7) : i==14 ? 1 : 20
        }));
        var route=VideoModule.BuildRoute(points,0);
        Assert.Equal(new[]{"stop","downhill"},route.Segments.Select(s=>s.Kind));
        Assert.All(route.Segments,s=>Assert.True(s.ToMs-s.FromMs>=3000));
        Assert.Equal(route.DistanceM!.Value,route.Segments.Sum(s=>s.DistanceM),6);
        Assert.Equal(11.35,route.At(9500)!.Speed,2);
    }

    [Fact]
    public async Task Montage_speed_peak_reserved_and_negative_endpoints()
    {
        await using var host=await Start();
        var (project_id,_)=await SkiProject();
        var pick=await Call("select",new {project_id,style="ski_highlights",limit=1});
        var e=pick.Get("episodes")[0];
        Assert.True(e.N("start")<=9300 && e.N("end")>9300);
        Assert.Contains("speed_peak",e.S("reason"));
        var first=(await Call("find",new {project_id,@event="visual",range=new {to_ms=6000}})).Get("matches").Get("items")[0];
        var event_ids=new[]{first.S("event_id")};
        var manual=await Call("select",new {project_id,style="ski_highlights",event_ids,after_ms=100,limit=2});
        Assert.Equal(2,manual.N("count"));
        Assert.Contains("speed_peak",manual.Get("episodes")[1].S("reason"));
        Assert.True((await Run("select",new {project_id,style="ski_highlights",event_ids,after_ms=100,limit=1})).IsError);
        var covered=await Call("select",new {project_id,style="ski_highlights",event_ids,after_ms=10000,limit=1});
        Assert.Equal(1,covered.N("count"));
        string selection_id=pick.S("selection_id");
        object Plan(bool extend,int before)=>new {schema=1,project_id,selection_id,
            cuts=new[]{new {episode_id="E001",in_ms=before,out_ms=-500,extend}}};
        Assert.True((await Run("edit",new {project_id,action="validate",plan=Plan(false,-2000)})).IsError);
        Assert.True((await Run("edit",new {project_id,action="validate",plan=Plan(true,-13000)})).IsError);
        var saved=await Call("edit",new {project_id,action="save",plan=Plan(true,-2000)});
        Assert.Equal(1500,saved.N("duration_ms"));
        var video=await Job("render",new {project_id,edit_id=saved.S("edit_id")});
        Assert.InRange(video.Get("result").N("duration_ms"),1460,1540);
    }

    [Fact]
    public async Task Montage_map_interlude_hud_peak_and_source_maximum()
    {
        await using var host=await Start();
        var (project_id,selection_id)=await SkiProject();
        var cuts=new[]{new {episode_id="E001",out_ms=6000,speed_percent=100},
            new {episode_id="E001",out_ms=6000,speed_percent=150}};
        var overlays=new {speed=new {style="both",scope="source",smoothing_ms=450,threshold_kmh=60},
            altitude=true,map=true,g=new {mode="peaks",min_g=2.5,pre_ms=1500,post_ms=1500},
            titles=new[]{new {text="Спуск",from_ms=1000,to_ms=3500}}};
        var inserts=new object[]{new {type="map",after_cut=1,duration_ms=2000},new {type="map",at="end",duration_ms=2000}};
        var plan=new {schema=1,project_id,selection_id,cuts,overlays,inserts,transition=new {type="crossfade",duration_ms=400}};
        var saved=await Call("edit",new {project_id,action="save",plan});
        Assert.Equal(12000,saved.N("duration_ms"));
        string edit_id=saved.S("edit_id");
        var export=await Call("edit",new {project_id,edit_id,action="export"});
        var imported=await Call("edit",new {project_id,action="import",plan=export.Get("plan")});
        Assert.Equal(12000,imported.N("duration_ms"));
        var result=(await Job("render",new {project_id,edit_id})).Get("result");
        Assert.InRange(result.N("duration_ms"),11960,12040);
        string file=Path.Combine(Home,result.S("file"));
        InspectSynthetic(file,"descent");
        byte[] before=await PixelsAt(file,"0.4"),peak=await PixelsAt(file,"2.4"),late=await PixelsAt(file,"4.6");
        static int Reds(byte[] data)
        {
            int n=0;
            for (int y=600;y<688;y++)
            for (int x=520;x<660;x++)
            {
                int offset=3*(1280*y+x);
                if (data[offset]>165 && data[offset+1]<125) n++;
            }
            return n;
        }
        Assert.Equal(0,Reds(before));
        Assert.True(Reds(peak)>40);
        Assert.Equal(0,Reds(late));
        var full=await PixelsAt(file,"7.1");
        Assert.True(full[3*(1280*220+50)+2]>30);
        Assert.Empty(Directory.GetFiles(Home,"*.ass"));
    }

    [Fact]
    public async Task Montage_start_map_local_terrain_and_crossfade()
    {
        await using var host=await Start();
        var (project_id,selection_id)=await SkiProject();
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=0x435852:s=320x200","-frames:v","1",Path.Combine(Folder("Карта 1"),"hill.png"));
        var background=new {allow_background=true,root_id="card",file="hill.png",west=37.2498,east=37.2502,south=55.4999,north=55.5011};
        var cut=new {episode_id="E001",out_ms=3200};
        var start=new {type="map",at="start",duration_ms=2000};
        foreach (object other in new object[]{start,new {type="map",at="end"},new {type="map",after_cut=1}})
        {
            var invalid=new {schema=1,project_id,selection_id,cuts=new[]{cut},inserts=new[]{start,other}};
            Assert.True((await Run("edit",new {project_id,action="validate",plan=invalid})).IsError);
        }
        var plan=new {schema=1,project_id,selection_id,cuts=new[]{cut,cut,cut},format="9:16",
            transition=new {type="fadeblack",duration_ms=400},
            overlays=new {speed=new {style="dial"},map=true,background,g=new {mode="always"}},
            inserts=new object[]{new {type="map",at="start",duration_ms=2000},new {type="map",at=new {after_cut=2},duration_ms=2300}}};
        var saved=await Call("edit",new {project_id,action="save",plan});
        Assert.Equal(11500,saved.N("duration_ms"));
        var result=(await Job("render",new {project_id,edit_id=saved.S("edit_id")})).Get("result");
        Assert.InRange(result.N("duration_ms"),11460,11540);
        InspectSynthetic(Path.Combine(Home,result.S("file")),"vertical");
    }


    [Fact]
    public async Task Montage_still_overlays_opacity_fade_zoom_and_path_checks()
    {
        await using var host=await Start();
        var (project_id,selection_id)=await SkiProject();
        var dir=Folder("Карта 2");
        var red=Path.Combine(dir,"красная.png");
        var green=Path.Combine(dir,"green.jpg");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=red:s=320x180","-frames:v","1",red);
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=lime:s=640x360,drawbox=x=100:y=50:w=80:h=90:t=fill:c=blue","-frames:v","1",green);
        object Plan(object[] images)=>new {schema=1,project_id,selection_id,cuts=new[]{new {episode_id="E001",out_ms=4800}},images};
        object LocalImage(string file)=>new {root_id="B",file,start_ms=50,end_ms=4000};
        async Task Reject(object img)
        {
            var denied=await Run("edit",new {project_id,action="validate",plan=Plan([img])});
            Assert.True(denied.IsError);
            Assert.DoesNotContain(dir,denied.Error!.Reason);
        }
        await Reject(LocalImage("../Карта 2/green.jpg"));
        await Reject(LocalImage(green));
        await Reject(LocalImage("https://example.org/green.jpg"));
        await Reject(LocalImage("green.svg"));
        File.WriteAllText(Path.Combine(dir,"fake.jpg"),"no image");
        await Reject(LocalImage("fake.jpg"));
        using (var large=File.Create(Path.Combine(dir,"large.png"))) large.SetLength(20000001);
        await Reject(LocalImage("large.png"));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(CreateHardLinkW(Path.Combine(dir,"linked.jpg"),green,0));
            await Reject(LocalImage("linked.jpg"));
            File.Delete(Path.Combine(dir,"linked.jpg"));
        }
        await Reject(new {root_id="B",file="green.jpg",start_ms=0,end_ms=5000});
        await Reject(new {root_id="B",file="green.jpg",start_ms=0,end_ms=3000,opacity=1.1});
        var plan=Plan([new {root_id="B",file="красная.png",start_ms=400,end_ms=2000,mode="overlay",position="bottom_right",
            scale_percent=25,opacity=.6,fade_ms=400},
            new {root_id="B",file="green.jpg",start_ms=2400,end_ms=4400,mode="fullscreen",ken_burns=true,fade_ms=120}]);
        var saved=await Call("edit",new {project_id,action="save",plan});
        var edit_id=saved.S("edit_id");
        var exported=(await Call("edit",new {project_id,edit_id,action="export"})).Get("plan");
        Assert.Equal(64,exported.Get("images")[0].S("sha256").Length);
        var result=(await Job("render",new {project_id,edit_id})).Get("result");
        var file=Path.Combine(Home,result.S("file"));
        InspectSynthetic(file,"pictures");
        int at=3*(1280*620+1130);
        Assert.InRange((await PixelsAt(file,"0.2"))[at],0,10);
        Assert.InRange((await PixelsAt(file,"0.6"))[at],40,115);
        var visible=await PixelsAt(file,"1.1");
        Assert.InRange(visible[at],125,175);
        Assert.InRange(visible[3*(1280*100+100)],0,10);
        Assert.InRange((await PixelsAt(file,"2.2"))[at],0,10);
        var early=await PixelsAt(file,"2.7");
        var late=await PixelsAt(file,"4.1");
        Assert.True(early[at+1]>210 && late[at+1]>210);
        int border=3*(1280*150+180);
        Assert.True(early[border+1]>150 && late[border+2]>150);
        Assert.InRange((await PixelsAt(file,"4.6"))[at+1],0,10);
        Assert.Empty(Directory.GetFiles(Home,"picture-*"));
        File.WriteAllBytes(red,File.ReadAllBytes(red).Select((v,i)=>i==34 ? (byte)(v^1) : v).ToArray());
        var changed=await Finish((await Call("render",new {project_id,edit_id})).S("job_id"),expected:"failed");
        Assert.Equal("image_changed",changed.S("reason"));
        Assert.True((await Run("edit",new {project_id,action="import",plan=exported})).IsError);
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,ExactSpelling=true)]
    private static extern bool CreateHardLinkW(string link,string existing,nint reserved);

    [Fact]
    public async Task Montage_music_ducking_attenuates_test_signal_and_preserves_no_gps()
    {
        await using var host=await Start();
        await Clip("Карта 1",true);
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","sine=frequency=880:sample_rate=48000:duration=3",Path.Combine(Folder("Карта 1"),"tone.wav"));
        var project_id=(await Create()).S("project_id");
        await Job("scan",new {project_id,profile="off"});
        var selection_id=(await Call("select",new {project_id})).S("selection_id");
        async Task<double> Measure(object ducking,string name,string style)
        {
            var plan=new {schema=1,project_id,selection_id,cuts=new[]{new {episode_id="E001",out_ms=2800}},
                overlays=new {speed=new {style},g=new {mode="peaks"},titles=new[]{new {text="Без GPS",from_ms=0,to_ms=2000}}},
                music=new {root_id="card",file="tone.wav",volume_percent=80,ducking}};
            var saved=await Call("edit",new {project_id,action="save",plan});
            var result=(await Job("render",new {project_id,edit_id=saved.S("edit_id")})).Get("result");
            var file=Path.Combine(Home,result.S("file"));
            InspectSynthetic(file,name);
            var audio=Path.Combine(root,name+".pcm");
            await Cli("ffmpeg","-v","error","-ss","1","-i",file,"-t","1","-ac","1","-ar","48000","-f","s16le",audio);
            var pcm=File.ReadAllBytes(audio);
            double sine=0,cosine=0;
            for (int i=0;i<pcm.Length/2;i++)
            {
                double sample=BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i*2));
                double phase=2*Math.PI*i*880/48000;
                sine+=sample*Math.Sin(phase);
                cosine+=sample*Math.Cos(phase);
            }
            return Math.Sqrt(sine*sine+cosine*cosine)/pcm.Length;
        }
        double full=await Measure(false,"digital","digital");
        double reduced=await Measure(new {threshold=.01,ratio=12,attack_ms=10,release_ms=250},"missing","both");
        output.WriteLine($"880 Hz without ducking {full:F1}, with ducking {reduced:F1}");
        Assert.True(full>50 && reduced>0 && reduced<full*.6);
    }
}
