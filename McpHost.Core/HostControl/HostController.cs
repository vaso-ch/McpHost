using System.Diagnostics;
using McpHost.Core.Settings;

namespace McpHost.Core.HostControl;

public enum TrayHostState { Stopped, Starting, Ready, Stopping, Faulted, Unreachable }

/// <summary>One command owner for window and tray. Disposing detaches; only StopHostAsync sends stop.</summary>
public sealed class HostController : IDisposable
{
    private readonly SettingsStore _store;
    private readonly IHostProcessRunner _runner;
    private readonly Func<SettingsService, int, IHostControlClient> _clients;
    private readonly TimeSpan _startTimeout, _stopTimeout, _step;
    private readonly SemaphoreSlim _commands = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _starting;
    private IHostProcess? _process;
    private bool _disposed, _stopRequested, _busy;
    private int? _activePort;
    public SettingsService Settings { get; private set; }
    public TrayHostState State { get; private set; } = TrayHostState.Stopped;
    public HostStatus? Status { get; private set; }
    public string Message { get; private set; } = "No control command has been issued.";
    public int ConfiguredPort => Settings.Desired.Configuration.Host.Port;
    public int? ActivePort => _activePort;
    public int? OwnedProcessId => _process is { HasExited: false } ? _process.Id : null;
    public bool CanStart => !_disposed && !_busy && !_stopRequested && OwnedProcessId is null &&
        State is TrayHostState.Stopped or TrayHostState.Faulted or TrayHostState.Unreachable;
    public bool CanStop => !_disposed && !_stopRequested && State != TrayHostState.Stopping &&
        (State == TrayHostState.Ready || OwnedProcessId is not null || Status?.Liveness == true);
    public bool CanRestart => CanStop && !_busy;
    public event Action? Changed;
    public static TimeSpan PollInterval(bool visible) => TimeSpan.FromSeconds(visible ? 2 : 10);

    public HostController(SettingsStore store, IHostProcessRunner runner,
        Func<SettingsService, int, IHostControlClient>? clients = null,
        TimeSpan? startTimeout = null, TimeSpan? stopTimeout = null, TimeSpan? step = null)
    {
        _store = store; _runner = runner;
        _clients = clients ?? ((settings, port) => new HostControlClient(settings, port));
        _startTimeout = startTimeout ?? TimeSpan.FromSeconds(15);
        _stopTimeout = stopTimeout ?? TimeSpan.FromSeconds(18);
        _step = step ?? TimeSpan.FromMilliseconds(250);
        Settings = new SettingsService(store);
        LoadSettings();
    }
    private bool LoadSettings()
    {
        var result = Settings.Reload();
        if (!result.Success) Message = SettingsEditor.ErrorMessage(result.Error);
        return result.Success;
    }
    private void Notify() { if (!_disposed) Changed?.Invoke(); }
    private IHostControlClient Client() => _clients(Settings, _activePort ?? ConfiguredPort);
    private static bool IsActive(ApiKey key, DateTimeOffset now) =>
        !key.Revoked && (key.ExpiresAt is null || key.ExpiresAt > now);
    /// <summary>Persists SharedApplication + Operator when missing so Start/Stop work without a scavenger hunt.</summary>
    private bool EnsureControlKeys(bool requireApplication, out string note)
    {
        note = "";
        if (!LoadSettings()) return false;
        var now = DateTimeOffset.UtcNow;
        var keys = Settings.Desired.Keys;
        var hasApp = keys.Any(k => k.Role != KeyRole.Operator && IsActive(k, now));
        var hasOp = keys.Any(k => k.Role == KeyRole.Operator && IsActive(k, now));
        if ((hasApp || !requireApplication) && hasOp) return !requireApplication || Settings.CanStartListener;
        var next = keys;
        var generated = new List<string>();
        if (requireApplication && !hasApp)
        {
            next = next.Add(SettingsService.GenerateKey(KeyRole.SharedApplication));
            generated.Add("shared application");
        }
        if (!hasOp)
        {
            next = next.Add(SettingsService.GenerateKey(KeyRole.Operator));
            generated.Add("operator");
        }
        var saved = Settings.SaveAndApply(Settings.Desired with { Keys = next });
        if (!saved.Success)
        {
            Message = SettingsEditor.ErrorMessage(saved.Error);
            return false;
        }
        Settings = new SettingsService(_store);
        if (!LoadSettings()) return false;
        note = "Generated " + string.Join(" and ", generated) + " key" + (generated.Count > 1 ? "s" : "") + ". ";
        return !requireApplication || Settings.CanStartListener;
    }
    private void Show(StatusResult result)
    {
        Status = result.Status;
        if (result.Status is { } status)
        {
            _activePort ??= status.Port.Configured;
            State = status.Host.State switch
            {
                "ready" when status.Readiness => TrayHostState.Ready,
                "starting" => TrayHostState.Starting, "stopping" => TrayHostState.Stopping,
                "stopped" => TrayHostState.Stopped, _ => TrayHostState.Faulted
            };
        }
        else if (result.Failure == ControlFailure.MissingKey)
        {
            // Keys missing is not network unreachability; keep Stopped when nothing is owned.
            State = OwnedProcessId is null ? TrayHostState.Stopped : TrayHostState.Faulted;
        }
        else State = result.Failure == ControlFailure.Unreachable && OwnedProcessId is null ? TrayHostState.Stopped : TrayHostState.Unreachable;
    }
    public async Task PollAsync()
    {
        if (_disposed || !await _commands.WaitAsync(0)) return;
        try
        {
            var previous = State;
            if (!LoadSettings()) { State = TrayHostState.Faulted; Status = null; return; }
            if (_process is { HasExited: true })
            {
                if (State != TrayHostState.Stopping) Message = "The tracked host process has exited.";
                _process.Dispose(); _process = null;
            }
            using var client = Client();
            var result = await client.GetStatusAsync(_lifetime.Token);
            Show(result);
            if (result.Failure == ControlFailure.MissingKey) Message = Failure(ControlFailure.MissingKey, false);
            else if (result.Failure == ControlFailure.Unreachable && previous == TrayHostState.Ready) Message = "The host endpoint became unreachable. No replacement process was started.";
            else if (result.Failure is not (ControlFailure.None or ControlFailure.Unreachable)) Message = Failure(result.Failure, false);
            if (State == TrayHostState.Stopped) _activePort = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { State = TrayHostState.Faulted; Message = "Host status could not be checked."; }
        finally { _commands.Release(); Notify(); }
    }
    public async Task StartHostAsync()
    {
        if (!CanStart) return;
        _busy = true; Notify();
        var acquired = false;
        try
        {
            // A status poll may own the semaphore when Start is clicked. Queue the
            // accepted command instead of silently dropping the first click.
            await _commands.WaitAsync(_lifetime.Token);
            acquired = true;
            if (_disposed || _stopRequested || OwnedProcessId is not null ||
                State is not (TrayHostState.Stopped or TrayHostState.Faulted or TrayHostState.Unreachable)) return;
            await StartCoreAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { State = TrayHostState.Faulted; Message = "The host could not be launched. Check the installation and local execution policy."; }
        finally { _busy = false; if (acquired) _commands.Release(); Notify(); }
    }
    private async Task StartCoreAsync()
    {
        if (!LoadSettings()) { State = TrayHostState.Faulted; return; }
        using (var preflight = Client())
        {
            var result = await preflight.GetStatusAsync(_lifetime.Token);
            Show(result);
            if (result.Status is not null) { Message = "An existing host is running; Start was skipped."; return; }
            if (result.Failure is not (ControlFailure.Unreachable or ControlFailure.MissingKey)) { Message = Failure(result.Failure, false); return; }
        }
        if (OwnedProcessId is not null) { Message = "The tracked host is still running. Stop it before starting again."; return; }
        // New process must use persisted desired settings, including any pending port change.
        Settings = new SettingsService(_store);
        if (!EnsureControlKeys(requireApplication: true, out var generated))
        {
            State = TrayHostState.Faulted;
            if (string.IsNullOrEmpty(Message) || Message.StartsWith("No control", StringComparison.Ordinal))
                Message = "An active application/client key and valid settings are required to start the host.";
            return;
        }
        _activePort = ConfiguredPort;
        State = TrayHostState.Starting; Status = null;
        Message = generated + "Starting host.";
        Notify();
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _starting = starting;
        try
        {
            _process?.Dispose();
            var defaultPath = new SettingsStore().DirectoryPath;
            var path = string.Equals(_store.DirectoryPath, defaultPath, StringComparison.OrdinalIgnoreCase) ? null : _store.DirectoryPath;
            starting.Token.ThrowIfCancellationRequested();
            _process = _runner.Start(path);
            if (_process is null) { State = TrayHostState.Faulted; Message = "Host executable not found. Place the host output beside the tray or in its host subdirectory."; return; }
            Notify();
            using var client = Client();
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < _startTimeout)
            {
                starting.Token.ThrowIfCancellationRequested();
                if (_process.HasExited)
                {
                    // Allow the bounded stderr drain to finish classifying the early exit.
                    await Task.Delay(_step, starting.Token);
                    State = TrayHostState.Faulted; Message = _process.FailureMessage; return;
                }
                var result = await client.GetStatusAsync(starting.Token);
                if (result.Status is { Readiness: true } status && status.Host.Pid == _process.Id)
                { Show(result); Message = "Host is ready."; return; }
                await Task.Delay(_step, starting.Token);
            }
            State = TrayHostState.Unreachable; Message = "Timed out waiting for host readiness. The tracked process was not killed; check status or use Stop.";
        }
        finally { _starting = null; }
    }
    public async Task StopHostAsync() => await StopOrRestartAsync(false);
    public async Task RestartHostAsync() => await StopOrRestartAsync(true);
    private async Task StopOrRestartAsync(bool restart)
    {
        if (_disposed || _stopRequested || (restart ? !CanRestart : !CanStop)) return;
        _stopRequested = true; _starting?.Cancel(); Notify();
        await _commands.WaitAsync();
        _busy = true;
        try { if (!_disposed && await StopCoreAsync() && restart) await StartCoreAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception) { Message = "Host control could not complete. Check status before retrying."; }
        finally { _busy = false; _stopRequested = false; _commands.Release(); Notify(); }
    }
    private async Task<bool> StopCoreAsync()
    {
        if (!LoadSettings()) return false;
        // Prefer an operator key in settings; generate one if only an application key exists.
        EnsureControlKeys(requireApplication: false, out var generated);
        using var client = Client();
        var started = Stopwatch.GetTimestamp();
        var result = await client.StopAsync(_lifetime.Token);
        // A child can be owned before Kestrel begins listening. Give explicit Stop a bounded chance to reach it.
        while (result == ControlFailure.Unreachable && OwnedProcessId is not null && Stopwatch.GetElapsedTime(started) < _stopTimeout)
        {
            await Task.Delay(_step, _lifetime.Token);
            result = await client.StopAsync(_lifetime.Token);
        }
        if (result != ControlFailure.None)
        {
            Message = (string.IsNullOrEmpty(generated) ? "" : generated) + Failure(result, true);
            return false;
        }
        State = TrayHostState.Stopping; Message = (string.IsNullOrEmpty(generated) ? "" : generated) + "Stopping host; waiting for graceful shutdown."; Notify();
        while (Stopwatch.GetElapsedTime(started) < _stopTimeout)
        {
            var status = await client.GetStatusAsync(_lifetime.Token);
            if (_process is { HasExited: true } || (_process is null && status.Failure == ControlFailure.Unreachable))
            {
                _process?.Dispose(); _process = null; _activePort = null; Status = null;
                State = TrayHostState.Stopped; Message = "Host stopped.";
                Settings = new SettingsService(_store); LoadSettings(); Notify(); return true;
            }
            Status = status.Status;
            await Task.Delay(_step, _lifetime.Token);
        }
        State = TrayHostState.Unreachable; Message = "Timed out waiting for shutdown. No process was killed and Restart was cancelled.";
        return false;
    }
    private static string Failure(ControlFailure failure, bool stop) => failure switch
    {
        ControlFailure.MissingKey when stop => "An active local operator key is required to stop or restart the host. Configure it in Settings.",
        ControlFailure.MissingKey => "No application or operator key is configured. Start will generate keys automatically, or open Settings to add them.",
        ControlFailure.Unauthorized => "Host authentication was rejected. Check keys in Settings.",
        ControlFailure.Unreachable => "The host endpoint is unreachable.",
        ControlFailure.Timeout => "The host request timed out. No additional host was started.",
        _ => "The configured endpoint did not return a valid host response. Check port availability."
    };
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel(); _process?.Dispose();
        // No StopAsync and no process termination. Exit tray is independent of host lifetime.
    }
}

