using McpHost.Core.Settings;
using McpHost.Contracts.Modules;
using System.Text.Json;

namespace McpHost.Core.Telegram;

public sealed record BotReceiverStatus(string ReceiverState, DateTimeOffset? LastPollAt, string LastErrorCode, int QueueDepth);

internal sealed class TelegramBotReceiver(TelegramBotManager bot, SettingsService settings, string slot) : IAsyncDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _stop;
    private Task? _task;
    private volatile TelegramCommandRouter? _router;
    private volatile BotReceiverStatus _status = new("stopped", null, "", 0);
    private string? _credential;
    private TelegramBotSettings? _policy;
    internal DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    internal BotReceiverStatus Status => _status;

    private bool Valid()
    {
        var c = settings.Current.Configuration;
        return c.Modules.TelegramBot && SettingsValidation.TelegramBotError(c.TelegramBot, true) == null &&
            c.TelegramBot.Profiles.Any(p => p.TokenSlot == slot);
    }
    internal void Start()
    {
        lock (_sync)
        {
            if (_task != null || !Valid() || !bot.Configured) return;
            _stop = new();
            var ct = _stop.Token;
            _task = Task.Run(() => Supervise(ct));
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task? task;
        lock (_sync) { _stop?.Cancel(); task = _task; }
        if (task != null) await task.ConfigureAwait(false);
        lock (_sync) { _stop?.Dispose(); _stop = null; _task = null; _status = new("stopped", null, "", 0); }
    }
    internal Task<ModuleResult> Execute(string tool, JsonElement input, CancellationToken token)
    {
        var router = _router;
        if (!Valid() || router == null || !ReferenceEquals(_policy, settings.Current.Configuration.TelegramBot) ||
            _credential != bot.Token())
            return Task.FromResult(ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true));
        if (!settings.Current.Configuration.Modules.WriteEnabled &&
           BotToolCatalog.Tools.Any(t => t.Name == tool && t.Access == ToolAccess.Write))
            return Task.FromResult(ModuleResult.Failure(ToolErrorCode.FORBIDDEN));
        return router.ExecuteAsync(tool, input, token);
    }

    private async Task Supervise(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (Valid() && bot.Token() is string credential && bot.TryStartReceiver())
                    {
                        try { await Run(credential, ct).ConfigureAwait(false); }
                        finally { bot.EndReceiver(); }
                    }
                    else _status = new("waiting", null, "", 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { _status = new("waiting", null, "RECEIVER_UNAVAILABLE", 0); }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task Run(string credential, CancellationToken ct)
    {
        var policy = settings.Current.Configuration.TelegramBot;
        var initial = policy?.ForSlot(slot);
        if (initial == null) return;
        var root = ToolStorageService.ResolveRoot(settings);
        var identity = credential.Split(':')[0];
        var leaseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "McpHost", "Telegram", "Receivers");
        StorePermissions.PrepareDirectory(leaseDir);
        var leasePath = Path.Combine(leaseDir, identity + ".lock");
        StorePermissions.RejectLink(leasePath);
        using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var store = new TelegramBotStore(root, initial.TokenSlot + ":" + identity);
        var safe = settings.Diagnostics.Sanitizer;
        safe.Register([SecretValue.FromValue(credential)]);
        var endpoints = new AgentWebhookStore(settings.StorageDirectory!);
        foreach (var agent in initial.Agents) endpoints.Register(agent.Id, safe);
        using var adapter = new GrokRoutineWebhookAdapter(endpoints);
        var conn = bot.Connect(credential);
        var sender = new TelegramBotSender(store, () => initial, conn, bot.Gate);
        var hooks = new BotWebhookQueue(store, () => initial, endpoints, adapter);
        var router = new TelegramCommandRouter(store, () => initial, sender, hooks, safe,
            () => $"McpHost · запуск {StartedAt.ToOffset(TimeSpan.FromHours(3)):dd.MM HH:mm} МСК · приём {_status.ReceiverState}");
        var cache = new TelegramUpdatesCache<TelegramBotIncomingMessage>(bot.Gate,
            (offset, token) => conn.GetUpdatesAsync(checked((int)offset), 100, token), initialOffset: store.Offset, longPoll: true);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        bool Same()
        {
            var c = settings.Current.Configuration;
            return !token.IsCancellationRequested && c.Modules is { TelegramBot: true, WriteEnabled: true } &&
                ReferenceEquals(policy, c.TelegramBot);
        }
        _policy = policy;
        _credential = credential;
        _router = router;
        _status = new("starting", null, "", store.QueueDepth);
        List<Task> loops = [];
        try
        {
            if (!Same())
            {
                _status = _status with { ReceiverState = "paused" };
                while (!ct.IsCancellationRequested && Valid() && !settings.Current.Configuration.Modules.WriteEnabled &&
                      ReferenceEquals(policy, settings.Current.Configuration.TelegramBot) && bot.Token() == credential)
                    await Task.Delay(500, ct);
                return;
            }
            if (store.Number("SELECT count(*) FROM outbox WHERE bot=$b AND channel='telegram' AND state='pending' AND json_extract(payload,'$.Action')='commands'") == 0)
                sender.Queue(new("commands", initial.NotifyChatId, ""));
            loops.Add(Task.Run(async () =>
            {
                int failures = 0;
                while (Same() && !token.IsCancellationRequested)
                {
                    _status = _status with { ReceiverState = "polling" };
                    var page = await cache.GetAsync(cancellationToken: token);
                    if (!Same() || bot.Token() != credential) return;
                    _status = _status with { LastPollAt = store.Now };
                    if (!page.IsSuccess || page.Value == null)
                    {
                        int pause = Math.Max(page.RetryAfterSeconds ?? 0, Math.Min(300, 1 << Math.Min(9, failures++)));
                        _status = _status with { ReceiverState = "backoff", LastErrorCode = page.Error.ToString() };
                        await Task.Delay(TimeSpan.FromSeconds(pause), token);
                        continue;
                    }
                    failures = 0;
                    _status = _status with { LastErrorCode = "" };
                    foreach (var update in page.Value.Updates)
                    {
                        token.ThrowIfCancellationRequested();
                        var m = update.Payload;
                        if (!TelegramCommandRouter.Authorized(initial, m))
                        {
                            // No untrusted text or sender id is stored, even temporarily on disk.
                            store.Accept(update.UpdateId, null);
                            settings.Diagnostics.AuditFiles.Append(new { utc_time = store.Now, rejected_updates = 1, chat_id = m.ChatId });
                        }
                        else store.Accept(update.UpdateId, m with { Text = m.Text == null ? null : safe.Text(m.Text) });
                        await cache.AcknowledgeThroughAsync(update.UpdateId, token);
                    }
                    if (page.Value.Updates.Count == 0) await Task.Delay(100, token);
                }
            }, token));
            loops.Add(Pump(() => sender.RunOnceAsync(token)));
            loops.Add(Pump(() => hooks.RunOnceAsync(router.Report, token)));
            loops.Add(Task.Run(async () =>
            {
                long nextCleanup = 0, nextSpool = 0;
                while (Same() && !token.IsCancellationRequested)
                {
                    if (store.Ms >= nextCleanup) { store.Cleanup(initial.HistoryRetentionDays); nextCleanup = store.Ms + 86400000; }
                    if (store.Ms >= nextSpool) { await BotNotifySpool.DrainAsync(settings, router, slot, token); nextSpool = store.Ms + 60000; }
                    router.Expire();
                    for (int i = 0; i < 100 && Same() && store.ProcessNext(router.Route); i++) token.ThrowIfCancellationRequested();
                    _status = _status with { QueueDepth = store.QueueDepth };
                    await Task.Delay(250, token);
                }
            }, token));
            while (Same() && loops.All(t => !t.IsCompleted) && bot.Token() == credential)
                await Task.Delay(500, token);
        }
        finally
        {
            _router = null;
            _policy = null;
            _credential = null;
            await lifetime.CancelAsync();
            try { await Task.WhenAll(loops); }
            catch (OperationCanceledException) { }
        }

        Task Pump(Func<Task<bool>> step) => Task.Run(async () =>
        {
            while (Same() && !token.IsCancellationRequested)
                if (!await step()) await Task.Delay(150, token);
        }, token);
    }
}
