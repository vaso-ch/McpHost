using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    // Only a locally chosen root is read. Settings, keys, indexes, JPEGs and jobs are private to this test.
    public sealed class CameraPilotAttribute : TheoryAttribute
    {
        public CameraPilotAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MCPHOST_PILOT_VIDEO_ROOT")))
                Skip = "Set MCPHOST_PILOT_VIDEO_ROOT to an authorized local camera directory.";
        }
    }
    [CameraPilot]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Camera_pilot(bool proxies)
    {
        var path = Environment.GetEnvironmentVariable("MCPHOST_PILOT_VIDEO_ROOT")!;
        var options = new VideoSettings { Roots = [new("pilot", path)], UseProxies = proxies };
        Process? childProcess = null;
        int invocations = 0;
        await using var host = await Start(pilot: options, observer: (process, media) =>
        {
            Volatile.Write(ref childProcess, process);
            if (media) Interlocked.Increment(ref invocations);
        });
        using var current = Process.GetCurrentProcess();
        async Task<(string Id, JsonElement[] Items)> CreateSet(object sources)
        {
            var project = await Call("project",new { action = "create", sources, limit = 100 });
            return (project.S("project_id"),project.Get("sources").Get("items").EnumerateArray().ToArray());
        }
        var files = Directory.EnumerateFiles(path, "*", new EnumerationOptions
            { RecurseSubdirectories=true, AttributesToSkip=FileAttributes.ReparsePoint })
            .Where(f => Path.GetExtension(f).Equals(".mp4",StringComparison.OrdinalIgnoreCase))
            .OrderBy(f=>f,StringComparer.OrdinalIgnoreCase).Select(f=>new {root_id="pilot",folder=Path.GetRelativePath(path,f),camera="A"}).ToArray();
        Assert.InRange(files.Length,1,100);
        foreach (var set in files.Chunk(6).Take(proxies ? int.MaxValue : 1))
        {
            var project = await CreateSet(set);
            foreach (bool warm in new[]{false,true})
            {
                int before = invocations;
                long peak=0;
                var watch=Stopwatch.StartNew();
                var start = await Call("scan",new {project_id=project.Id, profile="off"});
                JsonElement status;
                do
                {
                    await Task.Delay(250);
                    current.Refresh();
                    long memory=current.WorkingSet64;
                    try
                    {
                        var running=Volatile.Read(ref childProcess);
                        if (running is {HasExited:false}) { running.Refresh(); memory+=running.WorkingSet64; }
                    }
                    catch (InvalidOperationException) { }
                    peak=Math.Max(peak,memory);
                    status=await Call("job",new {job_id=start.S("job_id")});
                    if (watch.Elapsed.TotalMinutes>45) throw new TimeoutException();
                } while (status.S("phase") is not ("done" or "partial" or "failed" or "cancelled"));
                watch.Stop();
                var info=await Call("project",new {project_id=project.Id, limit=100});
                var media=info.Get("sources").Get("items").EnumerateArray().Select(item=>item.Get("media")).ToArray();
                var cache=Directory.EnumerateFiles(Home).Sum(file=>new FileInfo(file).Length);
                output.WriteLine($"LRV={proxies}, warm={warm}, n={set.Length}, duration_ms={status.N("total_ms")}, elapsed_ms={watch.ElapsedMilliseconds}, " +
                    $"peak_bytes={peak}, cache_bytes={cache}, ffmpeg={invocations-before}, full_decodes={status.N("decodes")}, " +
                    $"lrv_used={media.Count(m=>m.S("proxy")=="lrv")}, accl={media.Count(m=>m.S("accelerometer")=="available")}, " +
                    $"gps={media.Count(m=>m.S("gps")=="available")}, partial={media.Count(m=>m.B("partial"))}, errors={status.N("errors")}");
                Assert.Equal("done",status.S("phase"));
            }
            if (set[0] != files[0]) continue;
            var board=await Run("board",new {project_id=project.Id,source_id=project.Items[0].S("source_id"),start_ms=0,step_ms=500});
            if (board.Data?.S("job_id") is {Length:>0} id)
            {
                await Finish(id);
                board=await Run("job",new {job_id=id,action="result"});
            }
            Assert.True(board.Jpeg?.Length>0,board.Error?.Reason);
            var budget=(await Call("project",new {project_id=project.Id})).Get("budget");
            output.WriteLine($"LRV={proxies}, sheets={budget.N("issued")}, pixels={budget.N("pixels")}");
        }
    }
}
