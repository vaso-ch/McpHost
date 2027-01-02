using System.Security.Cryptography;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    public sealed record SendRequest(string Client,string Bot,long Chat,string File,long Bytes);
    public Func<SendRequest,CancellationToken,Task<bool>>? ConfirmSend { get; init; }
    public TelegramApiGate? BotGate { get; init; }
    internal Func<string,long,Stream,CancellationToken,Task<int>>? UploadOverride { get; init; }
    private readonly SemaphoreSlim sending=new(1,1);

    private (string Slot,long Chat) Destination(Job job)
    {
        var current=settings.Current;
        var cfg=current.Configuration;
        if (!Authorized(job) || !cfg.Modules.TelegramBot ||
            !current.Keys.Any(k=>k.KeyId==job.Key && k.Scopes.Contains(new KeyScope("telegram_bot",Operation.Write))) ||
            cfg.TelegramBot.SlotForKey(job.Key) is not { } slot || !TelegramBotSender.Allowed(cfg.TelegramBot,cfg.TelegramBot.NotifyChatId))
            throw new Problem("telegram_bot_write_and_notification_chat_required");
        return (slot,cfg.TelegramBot.NotifyChatId);
    }

    private async Task<object> SendRender(Job job,CancellationToken ct)
    {
        if (ConfirmSend==null || BotGate==null) throw new Problem("owner_confirmation_requires_tray");
        var destination=Destination(job);
        Job render;
        lock (gate)
        {
            if (!jobs.TryGetValue(job.Args.S("render_job_id"),out var found) || found.Name!="video_render" ||
                found.Key!=job.Key || !found.Work.IsCompleted || found.Phase!="done" || found.RenderFile==null ||
                found.Args.S("preset","preview")=="preview") throw new Problem("own_completed_hd_or_uhd_render_required");
            render=found;
        }
        if (!await sending.WaitAsync(0,ct)) throw new Problem("confirmation_already_pending");
        try
        {
            await using var input=File.OpenRead(Data(render.RenderFile));
            if (input.Length>50000000) throw new Problem("render_again_with_target_max_mb_45");
            if (!SHA256.HashData(input).SequenceEqual(render.RenderHash!)) throw new Problem("render_changed");
            input.Position=0;
            job.Phase="awaiting_owner";
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var prompt=new SendRequest(job.Client,destination.Slot,destination.Chat,render.RenderFile,input.Length);
            if (!await ConfirmSend(prompt,deadline.Token).WaitAsync(deadline.Token)) throw new Problem("owner_declined");
            deadline.Token.ThrowIfCancellationRequested();
            job.Phase="sending";
            var sent=await BotGate.ExecuteAsync(async token =>
            {
                if (Destination(job)!=destination) throw new Problem("permission_revoked");
                token.ThrowIfCancellationRequested();
                if (UploadOverride!=null) return await UploadOverride(destination.Slot,destination.Chat,input,token);
                var secret=new TelegramBotTokenStore().Load(destination.Slot) ?? throw new Problem("missing_bot_token");
                using var http=new HttpClient(new HttpClientHandler { AllowAutoRedirect=false,UseProxy=false });
                var client=new TelegramBotClient(new TelegramBotClientOptions(secret) { RetryCount=0,RetryThreshold=0 },http);
                var message=await client.SendVideo(destination.Chat,InputFile.FromStream(input,"video.mp4"),
                    supportsStreaming:true,cancellationToken:token);
                return message.Id;
            },ct);
            if (!sent.IsSuccess) throw new Problem("send_unconfirmed_check_chat_before_retry");
            return new { sent=true,message_id=sent.Value };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new Problem("confirmation_expired"); }
        finally { sending.Release(); }
    }
}
