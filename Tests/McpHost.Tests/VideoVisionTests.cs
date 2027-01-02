using System.Net;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    private sealed record Label(string File,int StartMs,string Scene,string[] Labels);
    private sealed record Candidate(Label Label,double Score,string Tags);
    private sealed record Provider(string Name,string Revision);
    private sealed record Corpus(string Root,Provider[] Models,Label[] Rows);
    private static readonly string[] Queries=["лыжник близко","лес","панорама"];

    public sealed class VisionCorpusAttribute : FactAttribute
    {
        public VisionCorpusAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MCPHOST_VIDEO_LABELS")))
                Skip="Requires 48 human-labelled video intervals and locally installed models.";
        }
    }
    [VisionCorpus]
    public async Task Compare_installed_vision_models()
    {
        string manifest=Environment.GetEnvironmentVariable("MCPHOST_VIDEO_LABELS")!;
        var corpus=JsonSerializer.Deserialize<Corpus>(File.ReadAllText(manifest),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(corpus.Models.Length>=2);
        foreach (var model in corpus.Models) await CompareVision(corpus,model,null);
    }
    private async Task CompareVision(Corpus corpus,Provider provider,VisionMock? handler)
    {
        Assert.Equal(48,corpus.Rows.Length);
        Assert.All(corpus.Rows,x=>Assert.True(x.StartMs>=0 && x.StartMs%6000==0 && x.Scene.Length>0 &&
            x.Labels.All(Queries.Contains)));
        Assert.Equal(48,corpus.Rows.DistinctBy(x=>(x.File,x.StartMs)).Count());
        var options=new VideoSettings { Roots=[new("corpus",corpus.Root)],VisionLimit=48,VisionModel=provider.Name,
            VisionRevision=provider.Revision,ImageLimit=1,TimeoutSeconds=240 };
        await using var host=await Start(pilot:options,handler:handler);
        var candidates=new List<Candidate>();
        foreach (var group in corpus.Rows.GroupBy(x=>x.File,StringComparer.OrdinalIgnoreCase))
        {
            var project_id=(await Call("project",new {action="create",sources=new[]{new {root_id="corpus",folder=group.Key}}})).S("project_id");
            await Job("scan",new {project_id,profile="off"});
            async Task<JsonElement[]> Events(string kind)=>(await Call("find",new {project_id,@event=kind,limit=50}))
                .Get("matches").Get("items").EnumerateArray().ToArray();
            var visual=await Events("visual");
            Assert.Equal(group.Count(),visual.Length);
            var request=new {project_id,profile="speech+vision",speech=false};
            var id=(await Call("scan",request)).S("job_id");
            using var timeout=new CancellationTokenSource(TimeSpan.FromHours(2));
            while (true)
            {
                var status=await Call("job",new {job_id=id});
                if (status.S("phase")=="done") break;
                Assert.True(status.S("phase") is not ("failed" or "partial" or "cancelled"),
                    status.Get("result").Get("warnings").ToString()+" "+status.S("reason"));
                await Task.Delay(250,timeout.Token);
            }
            var tags=await Events("vision");
            Assert.Equal(group.Count(),tags.Length);
            foreach (var label in group)
            {
                var candidate=visual.Single(x=>x.N("start_ms")/6000==label.StartMs/6000);
                var tag=tags.Single(x=>Math.Abs(x.N("start_ms")-candidate.N("start_ms"))<=100);
                candidates.Add(new(label,candidate.Get("value").GetDouble(),tag.S("quote").Replace("лыжник рядом","лыжник близко")));
            }
            Assert.Equal(0,(await Call("project",new {project_id})).Get("budget").N("issued"));
        }
        ReportCandidates(candidates,provider.Name);
    }
    private void ReportCandidates(List<Candidate> candidates,string name)
    {
        Assert.Equal(48,candidates.Count);
        foreach (string query in Queries)
        foreach (bool model in new[]{false,true})
        {
            var top=candidates.OrderByDescending(c=>model && c.Tags.Contains(query)).ThenByDescending(c=>c.Score).Take(12).ToArray();
            int hits=top.Count(c=>c.Label.Labels.Contains(query));
            int duplicates=top.Length-top.DistinctBy(c=>c.Label.Scene).Count();
            int predicted=candidates.Count(c=>c.Tags.Contains(query));
            int correct=candidates.Count(c=>c.Tags.Contains(query) && c.Label.Labels.Contains(query));
            output.WriteLine($"{(model ? name : "baseline")} {query} hits={hits}/12 duplicate_scenes={duplicates}"+
                (model ? $" predicted={predicted} correct={correct} labelled={candidates.Count(c=>c.Label.Labels.Contains(query))}" : ""));
        }
    }

    [Fact]
    public async Task Unrestricted_local_analysis_cannot_raise_image_limit()
    {
        using var mock=new VisionMock();
        await using var host=await Start(handler:mock,pilot:new VideoSettings
        {
            Roots=[new("card",Folder("Карта 1")),new("B",Folder("Карта 2"))],
            VisionModel="local",VisionLimit=int.MaxValue,ImageLimit=1
        });
        await Clip("Карта 1",false,seconds:8);
        var project_id=(await Create()).S("project_id");
        await Job("scan",new {project_id,profile="speech+vision",speech=false});
        Assert.Equal(2,mock.Calls);
        await Call("find",new {project_id,text="панорама"});
        Assert.Equal(1,(await Call("project",new {project_id})).Get("budget").N("remaining"));
        var image=new {project_id,action="test"};
        Assert.NotNull((await Run("board",image)).Jpeg);
        Assert.Equal("budget_exhausted",(await Call("board",image)).S("reason"));
    }

    [Fact]
    public async Task Vision_benchmark_48_static_rows_mock()
    {
        var path=Path.Combine(Folder("corpus"),"static.mp4");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=white:s=160x90:r=2:d=288","-c:v","libx264",path);
        var rows=Enumerable.Range(0,48).Select(i=>new Label("static.mp4",6000*i,(i/2).ToString(),[Queries[i%3]])).ToArray();
        using var mock=new VisionMock();
        await CompareVision(new(Folder("corpus"),[],rows),new("local","mock-v1"),mock);
        Assert.Equal(48,mock.Calls);
    }

    private sealed class NoVision(bool installed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            if (request.Method==HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InsufficientStorage));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(
                JsonSerializer.Serialize(new {data=new[]{new {id="local",downloaded=installed}}})) });
        }
    }
    [Theory]
    [InlineData(true,"out_of_memory")]
    [InlineData(false,"missing_model")]
    public async Task No_vision_preserves_baseline_and_budget(bool installed,string error)
    {
        using var handler=new NoVision(installed);
        await using var host=await Start(handler:handler,vision:"local");
        await Clip("Карта 1",false);
        var project_id=(await Create()).S("project_id");
        var job=await Call("scan",new {project_id,profile="speech+vision",speech=false});
        var result=await Finish(job.S("job_id"),expected:"partial");
        Assert.Contains(error,result.Get("result").ToString());
        Assert.Equal(1,(await Call("select",new {project_id})).N("count"));
        Assert.Equal(12,(await Call("project",new {project_id})).Get("budget").N("remaining"));
    }
}
