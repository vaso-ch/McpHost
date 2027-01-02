using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private readonly AsyncLocal<Job?> runningJob=new();
    internal Diagnostics.CommandHistory? History { get; set; }
    internal IAgentTriggerAdapter? CompletionHook { get; init; }
    private sealed class Job(string name, JsonElement args, ModuleExecutionContext context, bool image, string fingerprint)
    {
        public readonly string Id = NewId(), Name = name, Fingerprint = fingerprint, Client = context.ClientId;
        public readonly string? Key = context.KeyId;
        public readonly JsonElement Args = args.Clone();
        public readonly bool Image = image;
        public CancellationTokenSource Stop = new();
        public Task Work = Task.CompletedTask;
        public volatile string Phase = "queued";
        public long Processed, Total, Cpu;
        public int Errors, Decodes, Cached;
        public string? Failure;
        public volatile string? Notification;
        public TaskCompletionSource<bool> Deferred = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? Result;
        public bool UsingProxy;
        public string? RenderFile;
        public byte[]? RenderHash;
        public Sheet? Sheet;
        public object Status() => new { job_id = Id, tool = Name, phase = Phase, processed_ms = Processed,
            media_cpu_ms=Cpu, total_ms = Total, errors = Errors, decodes = Decodes, cache_hits = Cached, reason = Failure, result = Result,
            notification = Notification, poll_seconds = Phase is "done" or "partial" or "failed" or "cancelled" ? 0 : 2 };
    }
    private readonly Dictionary<string, Job> jobs = [];
    public string Activity
    {
        get
        {
            lock (gate) return string.Join(", ",jobs.Values.Where(j => !j.Work.IsCompleted).OrderBy(j => j.Phase == "queued").Take(5)
                .Select(j => $"{j.Phase} {100*j.Processed/Math.Max(1,j.Total)}%")) is { Length: > 0 } s ? s : "idle";
        }
    }
    private bool Authorized(Job job)
    {
        var current = settings.Current;
        return current.Configuration.Modules.Video && current.Keys.Any(k =>
            k.KeyId == job.Key && k.ClientId == job.Client && !k.Revoked && !(k.ExpiresAt <= DateTimeOffset.UtcNow) &&
            k.Scopes.Contains(new KeyScope("video",Operation.Read)) &&
            (job.Image || current.Configuration.Modules.WriteEnabled && k.Scopes.Contains(new KeyScope("video",Operation.Write))));
    }
    private async Task<ModuleResult> Enqueue(string name, JsonElement args, ModuleExecutionContext c, bool image, CancellationToken ct)
    {
        var key = Hash(name + JsonSerializer.Serialize(args.EnumerateObject().OrderBy(x => x.Name)));
        Job job;
        lock (gate)
        {
            if (!image && jobs.Values.FirstOrDefault(j => j.Key == c.KeyId && j.Fingerprint == key && !j.Work.IsCompleted) is { } old)
                return Ok(old.Status());
            if (jobs.Values.Count(j => !j.Work.IsCompleted) >= 32) return ModuleResult.Failure(ToolErrorCode.RATE_LIMITED,true);
            while (jobs.Count >= 128) jobs.Remove(jobs.Values.First(j => j.Work.IsCompleted).Id);
            job = new(name,args,c,image,key);
            jobs.Add(job.Id,job);
            StartJob(job, image);
        }
        if (image)
        {
            var ready = await Task.WhenAny(job.Work,Task.Delay(3000,ct)) == job.Work;
            job.Deferred.TrySetResult(!ready);
            if (ready) return Deliver(job,c,ct);
        }
        ct.ThrowIfCancellationRequested();
        return Ok(job.Status());
    }
    private Task<ModuleResult> JobCall(ModuleExecutionContext c, JsonElement a, CancellationToken ct)
    {
        lock (gate)
        {
            var action = a.S("action","status");
            if (action == "list" || a.S("job_id") == "")
                return Task.FromResult(Ok(Page(jobs.Values.Where(j => j.Key == c.KeyId && Authorized(j)).Select(j => j.Status()),a)));
            if (!jobs.TryGetValue(a.S("job_id"),out var j) || c.KeyId != j.Key || !Authorized(j))
                throw new Problem("unknown_job");
            switch (action)
            {
                case "cancel": j.Stop.Cancel(); break;
                case "resume" when j.Work.IsCompleted && j.Phase is "cancelled" or "failed" or "partial":
                    if (j.Name is "video_retime" or "video_copy" or "video_send") throw new Problem("check_result_before_retry");
                    j.Stop.Dispose();
                    j.Stop = new();
                    j.Phase = "queued";
                    j.Processed = j.Total = j.Errors = j.Cached = j.Decodes = 0;
                    j.Result = j.Failure = null;
                    j.Notification = null;
                    StartJob(j,false);
                    break;
                case "result" when j.Image && j.Work.IsCompleted: return Task.FromResult(Deliver(j,c,ct));
                case "result" or "status": break;
                default: return Task.FromResult(Error("video_job — используйте list, status, result, cancel или resume для завершённого задания."));
            }
            return Task.FromResult(Ok(j.Status()));
        }
    }
    private void StartJob(Job j, bool inline)
    {
        j.Work = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,j.Stop.Token);
            var ct = linked.Token;
            runningJob.Value=j;
            j.Cpu=0;
            j.UsingProxy=false;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var group = Group(j.Client);
            var a = j.Args;
            try
            {
                await workers.WaitAsync(ct);
                try
                {
                    if (!Authorized(j)) throw new Problem("permission_revoked");
                    if (j.Name != "video_retime") CheckSpace();
                    j.Phase = j.Name[6..];
                    if (j.Name == "video_copy") j.Result = await Copy(group,a,ct);
                    else if (j.Name == "video_send") j.Result = await SendRender(j,ct);
                    else if (j.Name == "video_retime") j.Result = await Retime(group,a,ct);
                    else
                    {
                        var p = Open(group,a);
                        if (j.Image) j.Sheet = await Board(p,j.Name,a,ct);
                        else if (j.Name == "video_render") j.Result = await Render(p,j,ct);
                        else j.Result = await Scan(p,j,ct);
                    }
                    j.Phase = j.Errors == 0 ? "done" : "partial";
                }
                finally { workers.Release(); }
            }
            catch (Exception ex)
            {
                j.Phase = ct.IsCancellationRequested ? "cancelled" : "failed";
                j.Failure = ex is Problem ? ex.Message : ct.IsCancellationRequested ? "cancelled" :
                    ex is ArgumentException { ParamName:not null } arg && arg.Message.StartsWith("Задайте целое")
                        ? $"{j.Name} — {arg.ParamName}. {arg.Message.Split('(')[0].Trim()}" : "invalid_input_or_media";
                j.Errors++;
            }
            finally { History?.Record("video",j.Name+"_worker",started.ElapsedMilliseconds,j.Phase != "done",j.Cpu); }
        });
        var work = j.Work;
        var stopped = j.Stop.Token;
        if (config.Webhooks.TryGetValue(j.Client,out var agent))
            _ = NotifyAsync(j,work,inline,agent,stopped,lifetime.Token);
    }
    private async Task NotifyAsync(Job j,Task work,bool inline,string agent,CancellationToken stopped,CancellationToken host)
    {
        try
        {
            await work.ConfigureAwait(false);
            if (inline && !await j.Deferred.Task.ConfigureAwait(false)) return;
            if (stopped.IsCancellationRequested || !Authorized(j) || j.Work != work || settings.StorageDirectory == null) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopped,host);
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            using var local = CompletionHook == null ? new GrokRoutineWebhookAdapter(new AgentWebhookStore(settings.StorageDirectory)) : null;
            var hook = CompletionHook ?? local!;
            j.Notification = "pending";
            var payload = JsonSerializer.Serialize(new { job_id = j.Id, phase = j.Phase });
            var code = await hook.PostAsync(agent,payload,linked.Token).ConfigureAwait(false);
            if (j.Work == work) j.Notification = code is >= 200 and < 300 ? "delivered" : "failed";
        }
        catch (Exception)
        {
            if (j.Work == work) j.Notification = "failed";
        }
    }
}
