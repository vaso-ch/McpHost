using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    [Fact]
    public void Ffmpeg_windows_exit_code_is_distinct_from_media_error()
    {
        Assert.Equal("ffmpeg_access_violation",VideoModule.ProcessFailure("ffmpeg",unchecked((int)0xc0000005)));
        Assert.Equal("ffmpeg_failed",VideoModule.ProcessFailure("ffmpeg",1));
    }

    [Fact]
    public async Task Ffmpeg_accepts_process_scoped_windows_error_mode()
    {
        if (!OperatingSystem.IsWindows()) return;
        var start=new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardError=true
        };
        foreach (string arg in new[]{"-v","error","-f","rawvideo","-video_size","2x2","-pixel_format","gray","-i","pipe:0","-f","null","-"})
            start.ArgumentList.Add(arg);
        using var child=System.Diagnostics.Process.Start(start)!;
        using var job=MediaProcessJob.Attach(child);
        await child.StandardInput.BaseStream.WriteAsync(new byte[4]);
        child.StandardInput.Close();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(job);
        Assert.Equal(0,child.ExitCode);
    }

    [Fact]
    public async Task Retime_root_and_project_update_in_place_preserving_gpmd()
    {
        await using var host = await Start();
        await TimedTrack(true);
        const string file = "GPS9.mp4", utc = "2025-12-15T01:02:03Z";
        var path = Path.Combine(Folder("Карта 1"),file);
        byte[] original = File.ReadAllBytes(path);
        async Task<string> Failure(string relative) =>
            (await Finish((await Call("retime",new {root_id="card",file=relative,utc})).S("job_id"),expected:"failed")).S("reason");
        Assert.NotEmpty(await Failure("../GPS9.mp4"));
        File.SetAttributes(path,FileAttributes.ReadOnly);
        try { Assert.Equal("read_only",await Failure(file)); }
        finally { File.SetAttributes(path,FileAttributes.Normal); }
        Assert.Equal(original,File.ReadAllBytes(path));
        var project = await Create();
        var result=(await Job("retime",new {root_id="card",file,utc})).Get("result");
        Assert.True(result.B("container_updated"));
        Assert.False(result.TryGetProperty("backup",out _));
        Assert.Single(Directory.EnumerateFiles(Folder("Карта 1")));
        Assert.Equal(DateTimeOffset.Parse(utc).UtcDateTime,File.GetLastWriteTimeUtc(path));
        Assert.Equal(DateTimeOffset.Parse(utc).UtcDateTime,File.GetCreationTimeUtc(path));
        var updated=File.ReadAllBytes(path);
        Assert.Equal(original.Length,updated.Length);
        Assert.True(updated.AsSpan().IndexOf(Packet(true))>0);
        var permitted=new HashSet<int>();
        foreach (string atom in new[]{"mvhd","tkhd","mdhd"})
        {
            int pos=0;
            while (original.AsSpan(pos).IndexOf(System.Text.Encoding.ASCII.GetBytes(atom)) is int offset && offset>=0)
            {
                pos+=offset+8;
                permitted.UnionWith(Enumerable.Range(pos,8));
                Assert.Equal(3848605323L,BinaryPrimitives.ReadUInt32BigEndian(updated.AsSpan(pos)));
                Assert.Equal(updated[pos..(pos+4)],updated[(pos+4)..(pos+8)]);
            }
        }
        Assert.All(Enumerable.Range(0,original.Length).Where(i=>original[i]!=updated[i]),i=>Assert.Contains(i,permitted));
        var relabel=await Job("retime",new {project_id=project.S("project_id"),
            source_id=project.Get("sources").Get("items")[0].S("source_id"),mode="filesystem",utc="2024-02-01T00:00:00Z"});
        Assert.False(relabel.Get("result").B("container_updated"));
        Assert.Equal(updated,File.ReadAllBytes(path));
        Assert.Equal(2024,File.GetLastWriteTimeUtc(path).Year);
        Assert.Single(Directory.EnumerateFiles(Folder("Карта 1")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retime_legacy_setting_is_ignored_and_dropped_on_save(bool oldValue)
    {
        var store=new SettingsStore(root);
        var options=new VideoSettings { Roots=[new("card",Folder("Карта 1"))] };
        Assert.True(store.Save(new AppSettings { Configuration=new() {Video=options} }).Success);
        string settingsFile=Path.Combine(root,"settings.json");
        var doc=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settingsFile))!;
        var video=doc["configuration"]!["video"]!;
        video["allowRetimingImports"]=oldValue;
        File.WriteAllText(settingsFile,doc.ToJsonString());
        var loaded=store.Load();
        Assert.True(loaded.Success);
        video["unknownVideoOption"]=true;
        File.WriteAllText(settingsFile,doc.ToJsonString());
        Assert.False(store.Load().Success);
        Assert.True(store.Save(loaded.Settings!).Success);
        Assert.DoesNotContain("allowRetimingImports",File.ReadAllText(settingsFile));
        await using var host=await Start(pilot:loaded.Settings!.Configuration.Video);
        string path=await Clip("Карта 1",true,seconds:1);
        var target=new {root_id="card",file=Path.GetFileName(path),utc="2024-01-01T00:00:00Z"};
        await Job("retime",target);
        var result=await Cli("ffprobe","-v","error","-of","json","-show_entries","format_tags=creation_time",path);
        Assert.Equal(DateTimeOffset.Parse(target.utc),DateTimeOffset.Parse(JsonSerializer.Deserialize<JsonElement>(result)
            .Get("format").Get("tags").S("creation_time")));
        Assert.Single(Directory.EnumerateFiles(Folder("Карта 1")));
    }

    [Fact]
    public async Task Retime_validates_before_writing_and_can_restore_only_header_bytes()
    {
        var path=await Clip("Карта 1",true,seconds:1);
        byte[] bytes=File.ReadAllBytes(path);
        var utc=DateTimeOffset.Parse("2025-05-04T12:34:56Z");
        using (var invalid=new MemoryStream([..bytes,0,0,0,30,1,2,3,4],writable:false))
            Assert.Throws<InvalidDataException>(()=>VideoModule.MovieTimeFields(invalid,utc,default));
        using (var file=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var fields=VideoModule.MovieTimeFields(file,utc,default);
            Assert.Equal(5,fields.Count);
            Assert.All(fields,x=>Assert.Equal(8,x.Original.Length));
            VideoModule.WriteTimes(file,fields,false,default);
            VideoModule.WriteTimes(file,fields,true,default);
        }
        Assert.Equal(bytes,File.ReadAllBytes(path));
        Assert.Single(Directory.EnumerateFiles(Folder("Карта 1")));
    }

    private sealed class CompletionProbe : IAgentTriggerAdapter
    {
        public ConcurrentQueue<(string Agent,string Json)> Messages { get; } = new();
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<int> PostAsync(string agentId,string json,CancellationToken token)
        {
            Messages.Enqueue((agentId,json));
            await Gate.Task.WaitAsync(token);
            return agentId=="alpha" ? 204 : 503;
        }
    }
    [Fact]
    public async Task Concurrent_jobs_return_before_webhooks_and_isolate_clients()
    {
        var probe=new CompletionProbe();
        await using var host=await Start(pilot:new VideoSettings
        {
            Roots=[new("card",Folder("Карта 1")),new("B",Folder("Карта 2"))],
            Groups=ImmutableDictionary<string,string>.Empty.Add("parent","family").Add("child","family"),
            Webhooks=ImmutableDictionary<string,string>.Empty.Add("parent","alpha").Add("child","beta"),
            Workers=5
        },hook:probe);
        for (int i=0;i<5;i++) await Clip("Карта 1",false,$"clip-{i}.mp4",1);
        var p=await Create();
        var jobs=await Task.WhenAll(p.Get("sources").Get("items").EnumerateArray().Select(async (s,i)=>
        {
            var key=i<4 ? parent : child;
            var j=await Call("scan",new {project_id=p.S("project_id"),source_id=s.S("source_id")},key);
            return (Id:j.S("job_id"),Key:key);
        }));
        try
        {
            Assert.Equal(4,(await Call("job",new {action="list"})).N("count"));
            Assert.Equal(1,(await Call("job",new {action="list"},child)).N("count"));
            Assert.True((await Run("job",new {job_id=jobs[0].Id,action="cancel"},child)).IsError);
            await Task.WhenAll(jobs.Select(j=>Finish(j.Id,j.Key)));
            for (int k=0;k<100 && probe.Messages.Count<5;k++) await Task.Delay(20);
            Assert.Equal(5,probe.Messages.Count);
            foreach (var (agent,json) in probe.Messages)
            {
                using var doc=JsonDocument.Parse(json);
                var data=doc.RootElement;
                Assert.Equal(2,data.EnumerateObject().Count());
                Assert.Equal("done",data.S("phase"));
                var j=jobs.Single(j=>j.Id==data.S("job_id"));
                Assert.Equal(j.Key==parent ? "alpha" : "beta",agent);
                var result=await Call("job",new {action="result",job_id=j.Id},j.Key);
                Assert.Equal(1,result.Get("result").N("sources"));
                Assert.Equal("pending",result.S("notification"));
            }
        }
        finally { probe.Gate.TrySetResult(); }
        foreach (var j in jobs)
        {
            string state="pending";
            for (int k=0;k<100 && state=="pending";k++)
            {
                await Task.Delay(20);
                state=(await Call("job",new {job_id=j.Id},j.Key)).S("notification");
            }
            Assert.Equal(j.Key==parent ? "delivered" : "failed",state);
        }
    }

    [Fact]
    public async Task Board_4_by_5_actual_pts_rotation_sar_and_end()
    {
        await using var host=await Start();
        var raw=Path.Combine(root,"plain.mp4");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=c=white:s=256x224:r=50:d=40",
            "-vf","setsar=7/4","-c:v","libx264","-preset","ultrafast",raw);
        await Cli("ffmpeg","-v","error","-display_rotation:v:0","90","-i",raw,"-c","copy",Path.Combine(Folder("Карта 1"),"поворот 8x7.mp4"));
        var project=await Create();
        var project_id=project.S("project_id");
        var source_id=project.Get("sources").Get("items")[0].S("source_id");
        var board=await LocalSheet("board",new {project_id,source_id,start_ms=30000,step_ms=500,count=20,columns=4,delivery="local"});
        Assert.Equal(20,board.N("count"));
        Assert.Equal(Enumerable.Range(0,20).Select(i=>30000+i*500),board.Get("times").EnumerateArray().Select(x=>x.GetInt32()));
        Assert.Equal(1024,board.N("width"));
        Assert.Equal(870,board.N("height"));
        var gray=Path.Combine(root,"gray.bin");
        await Cli("ffmpeg","-v","error","-i",board.S("local"),"-pix_fmt","gray","-f","rawvideo",gray);
        var pixels=File.ReadAllBytes(gray);
        for (int i=0;i<20;i++)
        {
            int start=i/4*174*1024+i%4*256;
            int width=Enumerable.Range(0,256).Count(x=>pixels[start+75*1024+x]>150);
            Assert.InRange(width,73,77);
            Assert.True(Enumerable.Range(150,24).Sum(y=>Enumerable.Range(0,256).Count(x=>pixels[start+y*1024+x]>180))>150);
        }
        Assert.Equal(0,(await Call("project",new {project_id})).Get("budget").N("issued"));
        var tail=await LocalSheet("board",new {project_id,source_id,start_ms=39959,step_ms=1,count=30,delivery="local"});
        Assert.Equal(2,tail.N("count"));
        Assert.Equal(174,tail.N("height"));
        var empty=await Run("board",new {project_id,source_id,start_ms=40000});
        Assert.Equal("empty_range",empty.Error?.Reason);
    }
}
