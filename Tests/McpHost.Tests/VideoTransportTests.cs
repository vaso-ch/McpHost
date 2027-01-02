using System.Text.Json;
using McpHost.Core.Modules;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    [Fact]
    public async Task Video_two_http_sessions_read_boards_choose_scene_and_request_track()
    {
        await TimedTrack(true);
        await TimedTrack(false);
        string source=Folder("Карта 1"),frames=Path.Combine(root,"cards.rgb");
        await using (var stream=File.Create(frames))
            foreach (var scene in ControlScenes().Take(20)) await stream.WriteAsync(SceneFrame(scene,0));
        await Cli("ffmpeg","-v","error","-f","rawvideo","-pixel_format","rgb24","-video_size","384x216",
            "-framerate","2","-i",frames,"-vf","tpad=start_mode=clone:start_duration=30",
            "-c:v","libx264","-pix_fmt","yuv420p",Path.Combine(source,"контроль.mp4"));
        await using var host=await GatewayTests.Fixture.Start(video:true,videoRoot:source);
        string project_id="",session="";
        byte[]? first=null;
        foreach (var client in new[]{host.Key,host.Other})
        {
            await host.Init(client);
            Assert.NotEqual(session,host.Session);
            session=host.Session!;
            async Task<JsonElement> CallMcp(string name,object arguments)
            {
                var request=JsonSerializer.Serialize(new {jsonrpc="2.0",id=9,method="tools/call",
                    @params=new {name="video_"+name,arguments}});
                var answer=await host.Rpc(request,client);
                var body=answer.Get("result");
                Assert.True(body.ValueKind==JsonValueKind.Object && !body.B("isError"),name+" failed");
                return body;
            }
            async Task<JsonElement> Complete(JsonElement body)
            {
                var data=body.Get("structuredContent");
                if (data.S("job_id") is not {Length:>0} id) return body;
                for (int i=0;i<200;i++)
                {
                    await Task.Delay(150);
                    var status=(await CallMcp("job",new {job_id=id})).Get("structuredContent");
                    if (status.S("phase")=="done") return await CallMcp("job",new {job_id=id,action="result"});
                    Assert.DoesNotContain(status.S("phase"),new[]{"cancelled","failed","partial"});
                }
                throw new TimeoutException();
            }
            if (project_id=="")
            {
                project_id=(await CallMcp("project",new {action="create",sources=new[]{new {root_id="card",camera="02"}}}))
                    .Get("structuredContent").S("project_id");
                await Complete(await CallMcp("scan",new {project_id,profile="off"}));
            }
            var project=(await CallMcp("project",new {project_id})).Get("structuredContent");
            Assert.DoesNotContain("lat_deg",project.ToString());
            var items=project.Get("sources").Get("items").EnumerateArray().ToArray();
            foreach (var item in items.Where(x=>x.Get("media").B("gpmf")))
            {
                var args=new {project_id,source_id=item.S("source_id")};
                var summary=await CallMcp("telemetry",args);
                Assert.DoesNotContain("lat_deg",summary.ToString());
                Assert.DoesNotContain("lon_deg",summary.ToString());
                var track=await CallMcp("telemetry",new {project_id,args.source_id,mode="track"});
                var point=track.Get("structuredContent").Get("points")[0].Get("values");
                Assert.Equal(55.5,point.Get("lat_deg").GetDouble());
                Assert.Equal(37.25,point.Get("lon_deg").GetDouble());
            }
            Assert.Equal(2,items.Count(x=>x.Get("media").B("gpmf")));
            var png=await Complete(await CallMcp("map",new {project_id,source_id=items.First(x=>x.Get("media").B("gpmf")).S("source_id")}));
            Assert.Equal("image/png",Assert.Single(png.Get("content").EnumerateArray(),x=>x.S("type")=="image").S("mimeType"));
            var source_id=items.Single(x=>!x.Get("media").B("gpmf")).S("source_id");
            var response=await Complete(await CallMcp("board",new {project_id,source_id,start_ms=30000,step_ms=500}));
            var image=Assert.Single(response.Get("content").EnumerateArray(),x=>x.S("type")=="image");
            Assert.Equal("image/jpeg",image.S("mimeType"));
            var bytes=image.Get("data").GetBytesFromBase64();
            if (first!=null) Assert.Equal(first,bytes);
            else if (Environment.GetEnvironmentVariable("MCPHOST_VIDEO_TEST_BOARD") is {Length:>0} destination)
            {
                // Optional local preview of generated test patterns only.
                using var preview=new FileStream(destination,FileMode.CreateNew,FileAccess.Write);
                preview.Write(bytes);
            }
            first=bytes;
            var times=response.Get("structuredContent").Get("times");
            Assert.Equal(20,times.GetArrayLength());
            Assert.Equal(31000,times[2].GetInt32());
            var selected=(await CallMcp("select",new {project_id,range=new {from_ms=31000,to_ms=31500}}))
                .Get("structuredContent").Get("episodes")[0];
            Assert.Equal(source_id,selected.S("source_id"));
            Assert.Equal(31000,selected.N("start"));
        }
    }
}
