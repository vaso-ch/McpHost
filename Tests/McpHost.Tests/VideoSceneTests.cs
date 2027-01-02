using System.Diagnostics;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    // These are controlled illustrations, not ground truth about a family's archive.
    // Each distinct scene is shown twice, first still and then with a small pan.
    private sealed record Scene(string Background,int Person,int Variant,string[] Truth);
    private static Scene[] ControlScenes() =>
    [
        new("ridge",0,0,["панорама"]), new("trees",0,0,["лес"]),
        new("snow",1,0,["лыжник близко"]), new("snow",0,0,[]),
        new("ridge",2,1,["панорама"]), new("trees",1,1,["лес","лыжник близко"]),
        new("ridge",1,2,["панорама","лыжник близко"]), new("trees",2,2,["лес"]),
        new("snow",2,3,[]), new("trees",0,3,["лес"]),
        new("snow",1,4,["лыжник близко"]), new("ridge",0,4,["панорама"]),
        new("trees",1,5,["лес","лыжник близко"]), new("ridge",0,5,["панорама"]),
        new("snow",2,6,[]), new("snow",1,7,["лыжник близко"]),
        new("trees",0,7,["лес"]), new("ridge",1,7,["панорама","лыжник близко"]),
        new("ridge",2,8,["панорама"]), new("trees",2,8,["лес"]),
        new("snow",1,9,["лыжник близко"]), new("snow",0,10,[]),
        new("trees",0,10,["лес"]), new("ridge",0,11,["панорама"])
    ];

    private static byte[] SceneFrame(Scene scene,int pan)
    {
        const int w=384,h=216;
        var p=new byte[w*h*3];
        void Pixel(int x,int y,int color)
        {
            x+=pan;
            if ((uint)x>=w || (uint)y>=h) return;
            int offset=(y*w+x)*3;
            p[offset]=(byte)(color>>16); p[offset+1]=(byte)(color>>8); p[offset+2]=(byte)color;
        }
        void Spot(int x,int y,int radius,int color)
        {
            for (int dy=-radius;dy<=radius;dy++)
            for (int dx=-radius;dx<=radius;dx++)
                if (dx*dx+dy*dy<=radius*radius) Pixel(x+dx,y+dy,color);
        }
        void Line(int x,int y,int x2,int y2,int width,int color)
        {
            int n=Math.Max(1,Math.Max(Math.Abs(x2-x),Math.Abs(y2-y)));
            for (int i=0;i<=n;i++) Spot(x+(x2-x)*i/n,y+(y2-y)*i/n,width,color);
        }
        void Triangle(int x,int bottom,int height,int radius,int color)
        {
            for (int i=0;i<=height;i++)
            for (int dx=-radius*i/height;dx<=radius*i/height;dx++)
                Pixel(x+dx,bottom-height+i,dx>0 ? color : color+0x101010);
        }
        int v=scene.Variant;
        for (int y=0;y<h;y++)
        for (int x=-12;x<w+12;x++) Pixel(x,y,y<116+v ? 0x599add+0x010100*(y/2) : 0xe6f1f9);
        Spot(50+v*21,28,15,0xffefba);
        var random=new Random(339+v);
        if (scene.Background=="ridge")
        {
            for (int x=-24;x<460;x+=63)
            {
                int height=random.Next(65,125);
                Triangle(x,141,height,88,0x566989);
                Triangle(x,141-height*2/3,height/3,29,0xd9e6ec);
            }
        }
        if (scene.Background=="trees")
        {
            for (int layer=0;layer<2;layer++)
            for (int x=-10;x<440;x+=layer==0 ? 18 : 42)
            {
                int length=random.Next(80,151),baseY=153+random.Next(18);
                Line(x,baseY,x,baseY-40,3,0x413942);
                for (int i=0;i<3;i++) Triangle(x,baseY-10-i*length/4,length/2,26-5*i,layer==0 ? 0x325357 : 0x133934);
            }
        }
        for (int i=0;i<5;i++)
        {
            int x=random.Next(384),y=random.Next(182,216);
            Line(x,y,x+40,y-4,1,0xbed3ef);
        }
        if (scene.Person>0)
        {
            int x=100+v*17,scale=scene.Person==1 ? 4 : 1;
            int X(int dx)=>x+dx*scale;
            int Y(int dy)=>178+dy*scale;
            void Segment(int a,int b,int c,int d,int r,int col)=>Line(X(a),Y(b),X(c),Y(d),Math.Max(1,r*scale/2),col);
            int coat=v%2==0 ? 0xe83820 : 0xf78115;
            const int dark=0x152643;
            Segment(-20,2,19,-1,1,0x17659a); Segment(-15,5,21,2,1,0x17659a);
            Segment(0,-14,-5,-8,3,dark); Segment(-5,-8,-2,0,3,dark);
            Segment(0,-14,6,-9,3,dark); Segment(6,-9,9,1,3,dark);
            Segment(0,-15,2,-26,7,coat);
            Segment(2,-25,-9,-18,3,coat); Segment(2,-24,12,-21,3,coat);
            Segment(-9,-18,-16,0,0,dark); Segment(12,-21,16,0,0,dark);
            Spot(X(3),Y(-32),4*scale,dark); Segment(2,-32,6,-32,2,0x69cfe1);
        }
        return p;
    }

    private async Task<Corpus> SceneCorpus()
    {
        var scenes=ControlScenes();
        var dir=Folder("scenes");
        string input=Path.Combine(root,"scenes.rgb");
        var labels=new List<Label>();
        await using (var file=File.Create(input))
        for (int i=0;i<48;i++)
        {
            int id=i<24 ? i : (i*7)%24;
            var scene=scenes[id];
            labels.Add(new("control.mp4",i*6000,$"scene-{id}",scene.Truth));
            var still=SceneFrame(scene,0);
            for (int j=0;j<12;j++) await file.WriteAsync(i<24 ? still : SceneFrame(scene,j-6));
        }
        await Cli("ffmpeg","-v","error","-f","rawvideo","-pixel_format","rgb24","-video_size","384x216",
            "-framerate","2","-i",input,"-c:v","libx264","-threads","2","-pix_fmt","yuv420p","-g","12",Path.Combine(dir,"control.mp4"));
        return new(dir,[],[..labels]);
    }

    public sealed class SceneModelAttribute : FactAttribute
    {
        public SceneModelAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MCPHOST_VIDEO_CONTROL_MODEL")))
                Skip="Choose a local vision model to measure on 48 illustrated controls.";
        }
    }

    [SceneModel]
    public async Task Vision_installed_control_scenes()
    {
        var model=Environment.GetEnvironmentVariable("MCPHOST_VIDEO_CONTROL_MODEL")!;
        var corpus=await SceneCorpus();
        var sw=Stopwatch.StartNew();
        await using var host=await Start(pilot:new VideoSettings
        {
            Roots=[new("scenes",corpus.Root)],VisionModel=model,VisionRevision="control-grid-v1",TimeoutSeconds=240
        });
        Assert.Contains(model,await module.Available(default));
        var project_id=(await Call("project",new {action="create",sources=new[]{new {root_id="scenes"}}})).S("project_id");
        await Job("scan",new { project_id,profile="off" });
        var visual=(await Call("find",new {project_id,@event="visual",limit=50})).Get("matches")
            .Get("items").EnumerateArray().OrderBy(x=>x.N("start_ms")).ToArray();
        Assert.Equal(48,visual.Length);
        var candidates=new List<Candidate>();
        // Batch six of the same frames used to calculate the baseline. Do not include labels or identifiers.
        string[] codes=["N","P","F","S","PS","FS","FP","FPS"];
        var format=new {type="json_schema",json_schema=new {name="control",strict=true,
            schema=new {type="object",additionalProperties=false,required=new[]{"tiles"},properties=new {
                tiles=new {type="array",minItems=6,maxItems=6,items=new {type="string",@enum=codes}}}}}};
        const string prompt="This contact sheet has exactly 3 columns and 2 rows of separate ski images. "+
            "Classify each tile independently, left to right then top to bottom. F=forest, P=panoramic mountain view, "+
            "S=large close skier (ignore tiny people), N=none. Combine matching letters in FPS order. "+
            "Return only JSON with key tiles and an array of six strings, one per tile.";
        const int w=384,h=216;
        using var pixels=File.OpenRead(Path.Combine(root,"scenes.rgb"));
        var buffer=new byte[w*h*3];
        for (int offset=0;offset<48;offset+=6)
        {
            var grid=new byte[6*w*h*3];
            for (int i=0;i<6;i++)
            {
                int time=visual[offset+i].N("start_ms");
                Assert.Equal(corpus.Rows[offset+i].StartMs,time/6000*6000);
                pixels.Position=(long)(time/500)*buffer.Length;
                pixels.ReadExactly(buffer);
                for (int y=0;y<h;y++) Buffer.BlockCopy(buffer,y*w*3,grid,((i/3*h+y)*3+i%3)*w*3,w*3);
            }
            var jpeg=await module.Jpeg(grid,3*w,2*h,default);
            var answer=await module.VisionAnswer(jpeg,prompt,format,default);
            var tiles=answer.Strings("tiles");
            Assert.Equal(6,tiles.Length);
            for (int i=0;i<6;i++)
            {
                Assert.Contains(tiles[i],codes);
                var tags=string.Join(",",Queries.Where((q,k)=>tiles[i].Contains("SFP"[k])));
                candidates.Add(new(corpus.Rows[offset+i],visual[offset+i].Get("value").GetDouble(),tags));
            }
        }
        ReportCandidates(candidates,model);
        output.WriteLine($"elapsed_s={sw.Elapsed.TotalSeconds:F1}");
    }
}
