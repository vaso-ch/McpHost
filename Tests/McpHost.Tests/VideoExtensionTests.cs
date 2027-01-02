using System.Text;
using System.Text.Json;
using McpHost.Core.Modules;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    private static byte[] SlopePacket()
    {
        var points=Enumerable.Range(0,30).SelectMany(i => Ints(555000000+i*55,372500000+i*80,
            100000+Math.Abs(15-i)*500,i>=25 ? 0 : 8000+i*200,12500)).ToArray();
        byte[] Stream(params byte[][] b)=>Block("STRM",'\0',1,b.SelectMany(x=>x).ToArray());
        return Block("DEVC",'\0',1,[
            ..Stream(Block("GPSF",'l',4,Ints(3)),Block("SCAL",'l',4,Ints(10000000,10000000,1000,1000,1000)),
                Block("GPS5",'l',20,points)),
            ..Stream(Block("GRAV",'s',6,[0,1,0,0,0,0])),
            ..Stream(Block("TMPC",'f',4,Ints(BitConverter.SingleToInt32Bits(24.5f))),Block("ACCL",'s',6,[0,0,0,0,0,10])),
            ..Stream(Block("CORI",'s',8,[0,1,0,0,0,0,0,0])),
            ..Stream(Block("IORI",'s',8,[0,0,0,0,0,1,0,0])),
            ..Stream(Block("AALP",'b',2,[230,254])),
            ..Stream(Block("WNDM",'B',2,[1,54])),
            ..Stream(Block("TYPE",'c',1,"BBSSSSSBB"u8.ToArray()),Block("FACE",'?',14,new byte[14]),Block("FACE",'?',14,[])),
            ..Stream(Block("TYPE",'c',1,"Ff"u8.ToArray()), Block("SCEN",'?',8,[.."SNOW"u8.ToArray(),..Ints(BitConverter.SingleToInt32Bits(.75f))]))]);
    }
    [Fact]
    public void Video_extra_channels_and_segments_ignore_gaps()
    {
        var data=Gpmf.Parse(SlopePacket(),0,3000).ToArray();
        double? Value(string name)=>data.First(x=>x.Fields.ContainsKey(name)).Fields[name];
        Assert.Equal(1,Value("gravity_x"));
        Assert.Equal(1,Value("camera_q0"));
        Assert.Equal(1,Value("image_q2"));
        Assert.Equal(24.5,Value("temperature_c"));
        Assert.Equal(-26,Value("rms_dbfs"));
        Assert.Equal(54,Value("wind_meter"));
        Assert.Equal(1,Value("face_count"));
        Assert.Equal(1500,data.Last(x=>x.Channel=="face").Time);
        Assert.Equal(.75,Value("scene_SNOW"));
        var route=VideoModule.BuildRoute(data,0);
        Assert.Empty(route.Segments); // 2.9 s of fixes, below the minimum.
        var longRun=VideoModule.BuildRoute(Gpmf.Parse(SlopePacket(),0,30000),0);
        Assert.Equal(new[]{"downhill","uphill","stop"},longRun.Segments.Select(z=>z.Kind));
        Assert.Equal(7.5,route.DescentM);
        Assert.Equal(7,route.AscentM);
        Assert.True(route.MovingKmh>30 && route.DistanceM>20);
        var gap=VideoModule.BuildRoute(data.Select(x=>x.Time==1000 ? x with {Reason="no_fix"} : x),500);
        Assert.Null(gap.At(1000));
        Assert.True(gap.Points[0].Speed>route.Points[0].Speed);
        Assert.Equal(2,gap.Points[^1].Run);
    }

    [Fact]
    public async Task Video_ski_map_overlay_and_cover()
    {
        await using var host=await Start();
        await TimedTrack(false,SlopePacket());
        var project=await Create();
        var project_id=project.S("project_id");
        var source_id=project.Get("sources").Get("items")[0].S("source_id");
        await Job("scan",new {project_id,profile="off"});
        var report=await Call("telemetry",new {project_id,source_id,smoothing_ms=0});
        Assert.DoesNotContain("lat_deg",report.ToString());
        Assert.Equal(7.5,report.Get("derived").Get("descent_m").GetDouble());
        var legs=await Call("telemetry",new {project_id,source_id,mode="segments",smoothing_ms=0});
        Assert.Equal(3000,legs.N("min_segment_ms"));
        Assert.Empty(legs.Get("segments").EnumerateArray());
        Assert.DoesNotContain("lon_deg",legs.ToString());
        var map=await Run("map",new {project_id,source_id});
        if (map.Data?.S("job_id") is {Length:>0} id)
        {
            await Finish(id);
            map=await Run("job",new {job_id=id,action="result"});
        }
        Assert.True(map.IsPng,map.Error?.Reason);
        Assert.True(map.Jpeg!.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}));
        string bgFile=Path.Combine(Folder("Карта 1"),"base.png");
        await File.WriteAllBytesAsync(bgFile,map.Jpeg!);
        var background=new {allow_background=true,root_id="card",file="base.png",west=37.24,east=37.26,south=55.49,north=55.51};
        var local=await LocalSheet("map",new {project_id,source_id,background,delivery="local"});
        Assert.True(File.Exists(local.S("local")));
        var cover=await LocalSheet("thumbnail",new {project_id,source_id,delivery="local"});
        Assert.Equal(1280,cover.N("width"));
        var selection=await Call("select",new {project_id,mode="ski_highlights"});
        var selection_id=selection.S("selection_id");
        Assert.Contains("ski_highlights",selection.ToString());
        var cuts=new[]{new {episode_id="E001",out_ms=2400,speed_percent=150},new {episode_id="E001",out_ms=2000,speed_percent=100}};
        var overlays=new {speed=true,altitude=true,map=true,g=true,titles=new[]{new{text="Лыжи",from_ms=50,to_ms=1400}}};
        var plan=new {schema=1,project_id,selection_id,cuts,overlays,transition=new {type="crossfade",duration_ms=400},format="9:16"};
        var invalid=new {schema=1,project_id,selection_id,cuts,overlays=new {map=true,background=new {root_id="card",file="base.png"}}};
        Assert.Equal("explicit_map_permission_required",(await Run("edit",new {action="validate",project_id,plan=invalid})).Error?.Reason);
        var edit=await Call("edit",new {action="save",project_id,plan});
        Assert.Equal(3200,edit.N("duration_ms"));
        var edit_id=edit.S("edit_id");
        var rendered=(await Job("render",new {project_id,edit_id,target_max_mb=1})).Get("result");
        Assert.True(rendered.N("bytes")<=1000000);
        Assert.Equal(720,rendered.N("width"));
        Assert.Equal(1280,rendered.N("height"));
        var bytes=await File.ReadAllBytesAsync(Path.Combine(Home,rendered.S("file")));
        Assert.True(bytes.AsSpan().IndexOf("moov"u8)<bytes.AsSpan().IndexOf("mdat"u8));
        var export=await Call("edit",new {action="export",project_id,edit_id});
        Assert.True(export.Get("plan").Get("overlays").B("speed"));
        var imported=await Call("edit",new {action="import",project_id,plan=export.Get("plan")});
        Assert.Equal(3200,imported.N("duration_ms"));
        var withMap=new {schema=1,project_id,selection_id,cuts=new[]{cuts[0]},overlays=new {map=true,background}};
        var mapEdit=await Call("edit",new {action="save",project_id,plan=withMap});
        await Job("render",new {project_id,edit_id=mapEdit.S("edit_id")});
        if (Environment.GetEnvironmentVariable("MCPHOST_VIDEO_INSPECT_SYNTHETIC") is {Length:>0} path)
        {
            await File.WriteAllBytesAsync(Path.Combine(path,"map.png"),map.Jpeg!);
            await File.WriteAllBytesAsync(Path.Combine(path,"overlay.mp4"),bytes);
        }
    }

    [Fact]
    public async Task Video_send_requires_owner_and_exact_verified_render()
    {
        int prompts=0,uploads=0;
        bool approved=false;
        await using var host=await Start(confirm:(r,_)=>{
            prompts++;
            Assert.Equal(23456,r.Chat);
            Assert.True(r.Bytes>0);
            return Task.FromResult(approved);
        },upload:(slot,chat,stream,_)=>{
            Assert.Equal("hermes",slot);
            Assert.Equal(23456,chat);
            Assert.Equal(0,stream.Position);
            uploads++;
            return Task.FromResult(17);
        });
        await Clip("Карта 1",true);
        string project_id=(await Create()).S("project_id");
        await Job("scan",new {project_id,profile="off"});
        string selection_id=(await Call("select",new {project_id})).S("selection_id");
        var plan=new {schema=1,project_id,selection_id,cuts=new[]{new {episode_id="E001",out_ms=600}}};
        string edit_id=(await Call("edit",new {project_id,action="save",plan})).S("edit_id");
        var render=await Job("render",new {project_id,edit_id,preset="hd"});
        var request=new {render_job_id=render.S("job_id")};
        Assert.True((await Run("send",request,child)).IsError);
        Assert.True((await Run("send",new {request.render_job_id,confirm=true})).IsError);
        var denied=await Finish((await Call("send",request)).S("job_id"),expected:"failed");
        Assert.Equal("owner_declined",denied.S("reason"));
        Assert.Equal(0,uploads);
        approved=true;
        Assert.True((await Job("send",request)).Get("result").B("sent"));
        Assert.Equal(1,uploads);
        File.AppendAllText(Path.Combine(Home,render.Get("result").S("file")),"x");
        var changed=await Finish((await Call("send",request)).S("job_id"),expected:"failed");
        Assert.Equal("render_changed",changed.S("reason"));
        Assert.Equal(2,prompts);
        Assert.Equal(1,uploads);
    }

    [Fact]
    public async Task Video_argument_guidance_and_local_models_only()
    {
        await using var host=await Start();
        Assert.Contains("project_id",(await Run("telemetry",new {})).Error!.Reason);
        Assert.Contains("action",(await Run("project",new {action="wrong"})).Error!.Reason);
        Assert.Contains("smoothing_ms",(await Run("telemetry",new {smoothing_ms="yes"})).Error!.Reason);
        Assert.Contains("tools/list",(await Run("typo",new {})).Error!.Reason);
        await Assert.ThrowsAsync<ArgumentException>(()=>VideoModule.InstalledModels(new() {BaseUrl="https://example.org/v1"},default));
    }

    [Fact]
    public async Task Video_companion_attributes_proxy_preview_and_music()
    {
        await using var host=await Start();
        string mp4=await Clip("Карта 1",true);
        var dir=Path.GetDirectoryName(mp4)!;
        string lrv=Path.Combine(dir,"GL010001.LRV"),thm=Path.ChangeExtension(mp4,".THM");
        await Cli("ffmpeg","-v","error","-i",mp4,"-vf","scale=160:90","-metadata","creation_time=2016-01-01T00:00:00Z","-f","mp4",lrv);
        File.WriteAllBytes(thm,[1,2,3]);
        var original=File.ReadAllBytes(lrv);
        var target=new {root_id="card",file=Path.GetFileName(mp4),utc="2027-01-01T09:15:33Z"};
        var before=File.ReadAllBytes(mp4);
        using (File.Open(thm,FileMode.Open,FileAccess.Read,FileShare.None))
            await Finish((await Call("retime",target)).S("job_id"),expected:"failed");
        Assert.Equal(before,File.ReadAllBytes(mp4));
        var result=await Job("retime",target);
        Assert.Equal(2,result.Get("result").Get("companions").GetArrayLength());
        foreach (var file in new[]{lrv,thm})
        {
            Assert.Equal(File.GetLastWriteTimeUtc(mp4),File.GetLastWriteTimeUtc(file));
            Assert.Equal(File.GetCreationTimeUtc(mp4),File.GetCreationTimeUtc(file));
        }
        Assert.Equal(original,File.ReadAllBytes(lrv));
        var project_id=(await Create()).S("project_id");
        await Job("scan",new {project_id,profile="off"});
        var selection_id=(await Call("select",new {project_id,style="ski_highlights"})).S("selection_id");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","sine=frequency=440:duration=0.7",Path.Combine(dir,"tone.wav"));
        var cut=new {episode_id="E001",out_ms=1400};
        var plan=new {schema=1,project_id,selection_id,cuts=new[]{cut,cut},
            music=new {root_id="card",file="tone.wav"},transition=new {type="fadeblack",duration_ms=400},
            overlays=new {speed=true,map=true,altitude=true}};
        var edit_id=(await Call("edit",new {project_id,action="save",plan})).S("edit_id");
        var preview=(await Job("render",new {project_id,edit_id,preset="preview"})).Get("result");
        Assert.Equal(1,preview.N("proxies"));
        Assert.InRange(preview.N("duration_ms"),2360,2440);
        var hd=(await Job("render",new {project_id,edit_id,preset="hd"})).Get("result");
        Assert.Equal(0,hd.N("proxies"));
        Assert.Contains(host.History.Snapshot().Points,x=>x.Module=="video" && x.Cpu>0);
        Assert.Contains(host.History.Snapshot().Recent,x=>x.Tool=="video_render_worker");
    }
}
