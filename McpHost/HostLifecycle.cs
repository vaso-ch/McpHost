using System.Diagnostics;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost;

public enum HostState { Starting, Ready, Stopping, Stopped, Faulted }

public sealed class HostLifecycle : IDisposable
{
    public static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    internal DateTimeOffset StartedAt => _startedAt;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HostState _state = HostState.Starting;
    private int _active;
    private bool _listening;
    public CancellationToken ShutdownToken => _shutdown.Token;

    public void Ready() { lock (_gate) { _listening = true; if (_state == HostState.Starting) _state = HostState.Ready; } }
    public void Stopped() { lock (_gate) { _listening = false; _state = HostState.Stopped; } }
    public void Faulted() { lock (_gate) { _listening = false; _state = HostState.Faulted; } }
    public void BeginStopping()
    {
        lock (_gate)
        {
            if (_state is HostState.Stopping or HostState.Stopped) return;
            _state = HostState.Stopping;
            _shutdown.CancelAfter(ShutdownBudget);
            if (_active == 0) _drained.TrySetResult();
        }
    }

    internal IDisposable? Enter(bool count)
    {
        lock (_gate)
        {
            if (_state != HostState.Ready) return null;
            if (count) _active++;
            return new Admission(this, count);
        }
    }

    private sealed class Admission(HostLifecycle owner, bool count) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (!count || Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._gate)
                if (--owner._active == 0 && owner._state == HostState.Stopping) owner._drained.TrySetResult();
        }
    }

    internal async Task DrainAsync(CancellationToken token)
    {
        BeginStopping();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        try { await _drained.Task.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { }
    }

    public object Snapshot(SettingsService settings, ModuleRegistry registry, TelegramStatus? telegram = null, bool includeHistory = false)
    {
        var snapshot = settings.Capture();
        var statuses = registry.GetStatus();
        var modules = statuses.ToDictionary(s => s.ModuleId, s => (object)new
        {
            enabled = s.State != ModuleState.Disabled,
            lifecycle = JsonNamingPolicy.SnakeCaseLower.ConvertName(s.State.ToString()),
            connection = s.State == ModuleState.Ready ? "ready" : "not_connected",
            activity = s.ModuleId == "video" && s.State == ModuleState.Ready ? registry.VideoActivity : null,
            last_success_at = s.LastSuccessAt,
            error_code = s.Reason?.ToString()
        }, StringComparer.Ordinal);
        var flags = snapshot.Settings.Configuration.Modules;
        var user = statuses.FirstOrDefault(s => s.ModuleId == TelegramUserModule.ModuleId);
        if (user is null) modules["telegram_user"] = Stub(flags.TelegramUser);
        else modules["telegram_user"] = new
        {
            enabled = user.State != ModuleState.Disabled,
            lifecycle = JsonNamingPolicy.SnakeCaseLower.ConvertName(user.State.ToString()),
            connection = user.State == ModuleState.Disabled ? "not_connected" : telegram?.State ?? "not_connected",
            last_success_at = user.LastSuccessAt,
            error_code = user.Reason?.ToString() ?? (telegram?.Error == TelegramError.None ? null : telegram?.Error.ToString())
        };
        if (!modules.ContainsKey("telegram_bot")) modules["telegram_bot"] = Stub(flags.TelegramBot);
        if(registry.TelegramBot is { } bot && statuses.FirstOrDefault(s=>s.ModuleId=="telegram_bot") is { } info)
        {
            var receiver=bot.ReceiverStatus;
            modules["telegram_bot"]=new
            {
                enabled=info.State!=ModuleState.Disabled,lifecycle=JsonNamingPolicy.SnakeCaseLower.ConvertName(info.State.ToString()),
                connection=info.State==ModuleState.Ready?"ready":"not_connected",last_success_at=info.LastSuccessAt,
                error_code=info.Reason?.ToString(), receiver_state=receiver.ReceiverState,last_poll_at=receiver.LastPollAt,
                last_error_code=receiver.LastErrorCode,queue_depth=receiver.QueueDepth
            };
        }
        modules["bridge"] = Stub(false, installed: false);
        lock (_gate) return new
        {
            host = new
            {
                state = _state.ToString().ToLowerInvariant(),
                version = typeof(HostLifecycle).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                started_at = _startedAt,
                uptime_seconds = Stopwatch.GetElapsedTime(_started).TotalSeconds,
                pid = Environment.ProcessId,
                endpoint = $"http://127.0.0.1:{snapshot.Settings.Configuration.Host.Port}/mcp",
                config_revision = snapshot.Revision,
                last_check_at = DateTimeOffset.UtcNow
            },
            liveness = true,
            readiness = _state == HostState.Ready && _listening,
            port = new { configured = snapshot.Settings.Configuration.Host.Port, listening = _listening,
                state = _listening ? "listening" : "not_listening" },
            modules,
            history = includeHistory ? registry.History.Snapshot() : null,
            metrics = registry.Diagnostics.Metrics.Snapshot(statuses.Sum(s => s.PendingCalls),
                statuses.Sum(s => s.ActiveCalls), statuses.Select(s => s.LastSuccessAt).Max()),
            diagnostics = new { audit_available = registry.Diagnostics.AuditAvailable }
        };
    }

    private static object Stub(bool enabled, bool installed = true) => new
    {
        enabled, lifecycle = enabled || !installed ? "not_installed" : "disabled",
        connection = "not_connected", last_success_at = (DateTimeOffset?)null, error_code = (string?)null
    };
    public void Dispose() => _shutdown.Dispose();
}
