using System.Diagnostics;
using McpHost.Core.Diagnostics;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

public sealed class ModuleRegistry : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SettingsService _settings;
    private readonly TimeProvider _time;
    private readonly Guid _identity = Guid.NewGuid();
    private readonly Entry[] _entries;
    private readonly Dictionary<string, Entry> _modules;
    private readonly Dictionary<string, (Entry Entry, ToolDescriptor Tool)> _tools;
    private readonly ToolStorageService _storage;
    private SettingsSnapshot _policy;
    private int _running, _next;
    private bool _stopping, _disposed;

    public ModuleRegistry(SettingsService settings, IEnumerable<ModuleRegistration> registrations, TimeProvider? time = null)
    {
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _policy = settings.Capture();
        (_entries, _modules, _tools) = Build(registrations);
        if (_modules.GetValueOrDefault("video")?.Registration.Module is VideoModule video) video.History = History;
        _storage = new ToolStorageService(settings, _tools.Values.Select(value => value.Tool));
        foreach (var entry in _entries) entry.Enabled = entry.Registration.IsEnabled(_policy.Settings.Configuration.Modules);
        _settings.SettingsChanged += SynchronizePolicy;
    }

    public CommandHistory History { get; } = new();
    public DiagnosticsHub Diagnostics => _settings.Diagnostics;
    public string VideoActivity => _modules.GetValueOrDefault("video")?.Registration.Module is VideoModule video
        ? video.Activity : "";
    public TelegramBotModule? TelegramBot => _modules.TryGetValue(TelegramBotModule.ModuleId,out var entry)
        ? entry.Registration.Module as TelegramBotModule : null;

    public int ModuleCount => _entries.Length;
    public int RegisteredToolCount => _tools.Count;
    public override string ToString() => nameof(ModuleRegistry);

    // The only factory for a registry call context authenticates through the existing settings store.
    public RegistryCallContext? Authenticate(string? secret, DateTimeOffset? deadline = null, CancellationToken cancellationToken = default)
    {
        if (_settings.Authenticate(secret) is not { } authenticated) return null;
        SynchronizePolicy();
        lock (_sync)
        {
            if (_disposed || _stopping) return null;
            var key = _policy.Settings.Keys.FirstOrDefault(k => k.KeyId == authenticated.KeyId && k.Secret.Matches(secret) && Active(k));
            if (key is null) return null;
            var maximum = _time.GetUtcNow().AddSeconds(Limits.DeadlineSeconds);
            return new(_identity, key, Guid.NewGuid().ToString("N"), deadline is { } d && d < maximum ? d : maximum, cancellationToken);
        }
    }

    public ImmutableArray<ToolDescriptor> ListTools(RegistryCallContext? context)
    {
        SynchronizePolicy();
        lock (_sync)
        {
            var key = Resolve(context);
            if (_disposed || key is null) return [];
            return _tools.Values.Where(t => t.Entry.Enabled && Allowed(key, t.Entry, t.Tool))
                .Select(t => t.Tool).OrderBy(t => t.Name, StringComparer.Ordinal).ToImmutableArray();
        }
    }

    public ImmutableArray<RegistryModuleStatus> GetStatus()
    {
        SynchronizePolicy();
        lock (_sync) return _entries.Select(e => new RegistryModuleStatus(e.Descriptor.ModuleId,
            e.Enabled ? e.State : ModuleState.Disabled, e.Reason, e.LastSuccess,
            e.Queue.Count, e.Active.Count, _policy.Revision)).ToImmutableArray();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default) => await RefreshAsync(cancellationToken).ConfigureAwait(false);

    // Explicitly performs lifecycle transitions after a flag change; policy gates update synchronously.
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _storage.EnsureAll();
            SynchronizePolicy();
            foreach (var entry in _entries.Reverse())
            {
                bool stop;
                lock (_sync) stop = (!entry.Enabled || entry.NeedsRestart) && entry.Initialized && entry.Started;
                if (stop) await StopEntryAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            foreach (var entry in _entries)
            {
                bool alreadyStarted;
                lock (_sync)
                {
                    if (_stopping || _disposed) return;
                    if (!entry.Enabled) continue;
                    if (!DependenciesReady(entry)) { entry.State = ModuleState.Degraded; entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; continue; }
                    alreadyStarted = entry.Started;
                    if (!alreadyStarted) entry.State = ModuleState.Starting;
                }
                if (alreadyStarted)
                {
                    RefreshStatus(entry);
                    continue;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
                try
                {
                    if (!entry.Initialized)
                    {
                        await entry.Registration.Module.InitializeAsync(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
                        entry.Initialized = true;
                    }
                    await entry.Registration.Module.StartAsync(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
                    var status = entry.Registration.Module.GetStatus();
                    lock (_sync)
                    {
                        entry.Started = true;
                        entry.State = entry.Enabled ? ValidState(status.State) : ModuleState.Disabled;
                        entry.Reason = SafeReason(status.Reason);
                    }
                }
                catch (Exception error)
                {
                    Diagnostics.Log(DiagnosticCode.ModuleFailure, error);
                    lock (_sync) { entry.State = entry.Enabled ? ModuleState.Faulted : ModuleState.Disabled; entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; }
                }
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<ExecutionResult> ExecuteAsync(string toolName, string argumentsJson, RegistryCallContext? context)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await ExecuteCoreAsync(toolName, argumentsJson, context).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Diagnostics.Metrics.Record(result, elapsed);
        string module = "unknown", tool = "unknown";
        lock (_sync) if (toolName is not null && _tools.TryGetValue(toolName, out var registered))
        { module = registered.Entry.Descriptor.ModuleId; tool = registered.Tool.Name; }
        var code = result.Error?.Code.ToString() ?? result.ProtocolError?.Code.ToString();
        History.Record(module,tool,(long)Math.Round(elapsed),result.IsError);
        Diagnostics.Record(new(_time.GetUtcNow(), result.CorrelationId, null,
            context?.Owner == _identity ? context.Authenticated.ClientId : "anonymous", module, tool,
            result.Error?.Code == ToolErrorCode.CANCELLED ? AuditOutcome.Cancelled : result.Error?.Code == ToolErrorCode.TIMEOUT ? AuditOutcome.Timeout : result.IsError ? AuditOutcome.Error : AuditOutcome.Success,
            elapsed, code));
        return result;
    }

    private Task<ExecutionResult> ExecuteCoreAsync(string toolName, string argumentsJson, RegistryCallContext? context)
    {
        SynchronizePolicy();
        var correlation = context?.Owner == _identity ? context.CorrelationId : Guid.NewGuid().ToString("N");
        JsonElement arguments;
        try
        {
            if (argumentsJson is null || Encoding.UTF8.GetByteCount(argumentsJson) > Limits.MaxMessageBytes)
                return Task.FromResult(ExecutionResult.Protocol(correlation, ProtocolErrorCode.InvalidParams));
            using var parsed = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = 32 });
            arguments = parsed.RootElement.Clone();
        }
        catch (JsonException) { return Task.FromResult(ExecutionResult.Protocol(correlation, ProtocolErrorCode.ParseError)); }
        lock (_sync)
        {
            if (Resolve(context) is not { } key) return Done(correlation, ToolErrorCode.AUTH_REQUIRED);
            if (toolName is null || !_tools.TryGetValue(toolName, out var target))
                return Task.FromResult(toolName?.StartsWith("video_",StringComparison.Ordinal)==true
                    ? ExecutionResult.Failure(correlation,ToolErrorCode.INVALID_ARGUMENT,reason:"Неизвестная команда Video. Проверьте имя в tools/list.")
                    : ExecutionResult.Protocol(correlation, ProtocolErrorCode.InvalidParams));
            if (!target.Entry.Enabled) return Done(correlation, ToolErrorCode.MODULE_DISABLED);
            if (!Allowed(key, target.Entry, target.Tool))
                return Task.FromResult(ExecutionResult.Failure(correlation, ToolErrorCode.FORBIDDEN,
                    reason: (target.Entry.Registration.Module as IClientToolPolicy)?.DenialReason(toolName)));
            if (_stopping || _disposed || target.Entry.State != ModuleState.Ready || !DependenciesReady(target.Entry))
                return Done(correlation, ToolErrorCode.MODULE_UNAVAILABLE, true);
            if (arguments.ValueKind != JsonValueKind.Object)
                return Task.FromResult(target.Entry.Registration.Module is VideoModule
                    ? ExecutionResult.Failure(correlation,ToolErrorCode.INVALID_ARGUMENT,reason:"Для Video передайте arguments как объект JSON.")
                    : ExecutionResult.Protocol(correlation, ProtocolErrorCode.InvalidParams));
            if (context!.CancellationToken.IsCancellationRequested) return Done(correlation, ToolErrorCode.CANCELLED);
            var deadline = Min(context.Deadline, _time.GetUtcNow().AddSeconds(Limits.DeadlineSeconds));
            if (deadline <= _time.GetUtcNow()) return Done(correlation, ToolErrorCode.TIMEOUT, true);
            if (target.Entry.Queue.Count >= Limits.QueueCapacity) return Done(correlation, ToolErrorCode.RATE_LIMITED, true);
            var work = new Work(target.Entry, target.Tool, arguments, context, deadline, _time);
            work.Node = target.Entry.Queue.AddLast(work);
            work.Registration = work.Cancel.Token.Register(() => OnCancelled(work));
            Pump();
            return work.Completion.Task;
        }
    }

    private void SynchronizePolicy()
    {
        var snapshot = _settings.Capture();
        List<Work> cancel = [];
        lock (_sync)
        {
            if (_disposed || snapshot.Revision <= _policy.Revision) return;
            var previous = _policy.Settings.Configuration.TelegramBot;
            var videoChanged = !ReferenceEquals(_policy.Settings.Configuration.Video, snapshot.Settings.Configuration.Video) &&
                JsonSerializer.Serialize(_policy.Settings.Configuration.Video) != JsonSerializer.Serialize(snapshot.Settings.Configuration.Video)
                || _policy.Settings.Configuration.Storage != snapshot.Settings.Configuration.Storage;
            _policy = snapshot;
            foreach (var entry in _entries)
            {
                entry.Enabled = entry.Registration.IsEnabled(snapshot.Settings.Configuration.Modules);
                if (entry.Registration.Module is VideoModule && videoChanged) entry.NeedsRestart = true;
                if (!entry.Enabled) { entry.State = ModuleState.Disabled; entry.NeedsRestart = true; }
                else if (entry.State == ModuleState.Disabled) entry.State = ModuleState.Stopped;
                if (entry.Enabled && !DependenciesReady(entry))
                { entry.State = ModuleState.Degraded; entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; }
                foreach (var work in entry.Queue.Concat(entry.Active).ToArray())
                {
                    var key = Resolve(work.Context);
                    // Never deliver work accepted for a different bot before a key was reassigned.
                    bool moved = entry.Registration.Module is TelegramBotModule && key != null &&
                        previous?.SlotForKey(key.KeyId) != snapshot.Settings.Configuration.TelegramBot?.SlotForKey(key.KeyId);
                    var denied = !entry.Enabled ? ToolErrorCode.MODULE_DISABLED : moved ? ToolErrorCode.FORBIDDEN :
                        key is null ? ToolErrorCode.AUTH_REQUIRED : !Allowed(key, entry, work.Tool) ? ToolErrorCode.FORBIDDEN :
                        !DependenciesReady(entry) ? ToolErrorCode.MODULE_UNAVAILABLE : (ToolErrorCode?)null;
                    if (denied is { } code) { work.ForcedError = code; cancel.Add(work); }
                }
                foreach (var work in entry.Queue.Skip(Limits.QueueCapacity))
                {
                    work.ForcedError = ToolErrorCode.RATE_LIMITED;
                    if (!cancel.Contains(work)) cancel.Add(work);
                }
            }
        }
        foreach (var work in cancel) CancelSafely(work);
        lock (_sync) Pump();
    }

    private void OnCancelled(Work work)
    {
        bool dispose;
        lock (_sync)
        {
            dispose = !work.Running;
            if (work.Node is { } node) { work.Entry.Queue.Remove(node); work.Node = null; }
            work.Completion.TrySetResult(Cancelled(work));
            if (dispose) work.ActualCompletion.TrySetResult();
            Pump();
        }
        if (dispose) work.Dispose();
    }

    // Caller holds _sync. Only admission/counters are locked; module code runs on workers.
    private void Pump()
    {
        if (_stopping || _disposed) return;
        while (_running < Limits.Parallelism)
        {
            Entry? found = null;
            for (var i = 0; i < _entries.Length; i++)
            {
                var index = (_next + i) % _entries.Length;
                if (_entries[index].Queue.Count != 0) { found = _entries[index]; _next = (index + 1) % _entries.Length; break; }
            }
            if (found is null) return;
            var work = found.Queue.First!.Value;
            found.Queue.RemoveFirst(); work.Node = null;
            if (work.Completion.Task.IsCompleted) continue;
            work.Running = true; found.Active.Add(work); _running++;
            _ = Task.Run(() => RunAsync(work));
        }
    }

    private async Task RunAsync(Work work)
    {
        ExecutionResult result;
        try
        {
            SynchronizePolicy();
            ModuleExecutionContext execution;
            lock (_sync)
            {
                var key = Resolve(work.Context);
                if (!work.Entry.Enabled) { work.ForcedError = ToolErrorCode.MODULE_DISABLED; }
                else if (key is null) { work.ForcedError = ToolErrorCode.AUTH_REQUIRED; }
                else if (!Allowed(key, work.Entry, work.Tool)) { work.ForcedError = ToolErrorCode.FORBIDDEN; }
                if (work.ForcedError is not null || work.Cancel.IsCancellationRequested)
                { work.Completion.TrySetResult(Cancelled(work)); return; }
                if (!DependenciesReady(work.Entry))
                { work.Completion.TrySetResult(ExecutionResult.Failure(work.Context.CorrelationId, ToolErrorCode.MODULE_UNAVAILABLE, true)); return; }
                execution = new(key!.ClientId, work.Context.CorrelationId, work.Deadline, work.Cancel.Token,
                    _policy.Revision, key.Role == KeyRole.Client ? CallerRole.Client : CallerRole.SharedApplication,
                    key.Scopes.Where(s => s.Operation is Operation.Read or Operation.Write)
                        .Select(s => new ExecutionScope(s.ModuleId, s.Operation == Operation.Read ? ToolAccess.Read : ToolAccess.Write)).ToImmutableArray(),
                    new(Limits.PageSize, Limits.MaxPageSize, Limits.MaxMessageBytes), KeyId: key.KeyId);
            }
            execution = execution with { Storage = _storage.ForTool(work.Tool.Name) };
            var module = work.Entry.Registration.Module;
            var status = module.GetStatus();
            if (status.State != ModuleState.Ready)
            {
                lock (_sync) { work.Entry.State = ValidState(status.State); work.Entry.Reason = SafeReason(status.Reason); }
                result = ExecutionResult.Failure(execution.CorrelationId, ToolErrorCode.MODULE_UNAVAILABLE, true);
            }
            else if (!module.ValidateArguments(work.Tool.Name, work.Arguments))
                result = module is VideoModule video
                    ? ExecutionResult.Failure(execution.CorrelationId, ToolErrorCode.INVALID_ARGUMENT,
                        reason: video.ArgumentError(work.Tool.Name,work.Arguments))
                    : ExecutionResult.Protocol(execution.CorrelationId, ProtocolErrorCode.InvalidParams);
            else
            {
                var value = await module.ExecuteAsync(work.Tool.Name, work.Arguments, execution).ConfigureAwait(false);
                result = ConvertResult(execution.CorrelationId, value);
                if (result.ToJsonBytes().Length + 4 * (((result.Jpeg?.Length ?? 0) + 2) / 3) > execution.Limits.MaxResponseBytes)
                    result = ExecutionResult.Failure(execution.CorrelationId, ToolErrorCode.RESPONSE_TOO_LARGE);
            }
            if (work.Cancel.IsCancellationRequested || _time.GetUtcNow() >= work.Deadline) result = Cancelled(work);
            if (!result.IsError) lock (_sync) work.Entry.LastSuccess = _time.GetUtcNow();
            work.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException)
        {
            work.Completion.TrySetResult(work.Cancel.IsCancellationRequested
                ? Cancelled(work) : ExecutionResult.Failure(work.Context.CorrelationId, ToolErrorCode.CANCELLED));
        }
        catch (Exception error)
        {
            Diagnostics.Log(DiagnosticCode.ModuleFailure, error);
            // Neither exception text nor untrusted arguments cross the result boundary.
            lock (_sync) { work.Entry.State = ModuleState.Degraded; work.Entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; }
            work.Completion.TrySetResult(ExecutionResult.Failure(work.Context.CorrelationId, ToolErrorCode.MODULE_UNAVAILABLE, true));
        }
        finally
        {
            lock (_sync)
            {
                work.Entry.Active.Remove(work); _running--;
                work.ActualCompletion.TrySetResult();
                Pump();
            }
            work.Dispose();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        List<Work> active;
        lock (_sync)
        {
            _stopping = true;
            active = _entries.SelectMany(e => e.Queue.Concat(e.Active)).ToList();
            foreach (var entry in _entries) if (entry.Enabled) entry.State = ModuleState.Stopping;
            foreach (var work in active) work.ForcedError = ToolErrorCode.CANCELLED;
        }
        foreach (var work in active) CancelSafely(work);
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(active.Select(w => w.ActualCompletion.Task)).WaitAsync(linked.Token).ConfigureAwait(false);
                foreach (var entry in _entries.Reverse()) await StopEntryAsync(entry, linked.Token).ConfigureAwait(false);
            }
            finally { _lifecycle.Release(); }
        }
        catch (OperationCanceledException) { }
        lock (_sync) foreach (var entry in _entries)
        {
            entry.State = entry.Active.Count == 0 ? ModuleState.Stopped : ModuleState.Faulted;
            if (entry.Active.Count != 0) entry.Reason = ToolErrorCode.TIMEOUT;
        }
    }

    private void RefreshStatus(Entry entry)
    {
        try
        {
            var status = entry.Registration.Module.GetStatus();
            lock (_sync)
            {
                entry.State = entry.Enabled ? ValidState(status.State) : ModuleState.Disabled;
                entry.Reason = SafeReason(status.Reason);
            }
        }
        catch (Exception error)
        {
            Diagnostics.Log(DiagnosticCode.ModuleFailure, error);
            lock (_sync) { entry.State = entry.Enabled ? ModuleState.Faulted : ModuleState.Disabled; entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; }
        }
    }

    private async Task StopEntryAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (!entry.Initialized || !entry.Started) return;
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            Task[] pending;
            lock (_sync) pending = entry.Active.Select(w => w.ActualCompletion.Task).ToArray();
            await Task.WhenAll(pending).WaitAsync(linked.Token).ConfigureAwait(false);
            await entry.Registration.Module.StopAsync(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
            lock (_sync) { entry.Started = false; entry.NeedsRestart = false; entry.State = entry.Enabled ? ModuleState.Stopped : ModuleState.Disabled; }
        }
        catch (Exception error)
        {
            Diagnostics.Log(DiagnosticCode.ModuleFailure, error);
            lock (_sync) { entry.State = entry.Enabled ? ModuleState.Faulted : ModuleState.Disabled; entry.Reason = ToolErrorCode.MODULE_UNAVAILABLE; }
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync(CancellationToken.None);

    public async ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        lock (_sync) { if (_disposed) return; }
        _settings.SettingsChanged -= SynchronizePolicy;
        await StopAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync) _disposed = true;
        foreach (var entry in _entries)
        {
            Task[] pending;
            lock (_sync) pending = entry.Active.Select(w => w.ActualCompletion.Task).ToArray();
            if (pending.Length == 0) await DisposeModuleAsync(entry, cancellationToken).ConfigureAwait(false);
            else _ = DisposeAfterCallsAsync(entry, pending);
        }
    }

    private async Task DisposeAfterCallsAsync(Entry entry, Task[] pending)
    {
        await Task.WhenAll(pending).ConfigureAwait(false);
        await DisposeModuleAsync(entry).ConfigureAwait(false);
    }
    private async Task DisposeModuleAsync(Entry entry, CancellationToken cancellationToken = default)
    {
        try { await entry.Registration.Module.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch (Exception error) { Diagnostics.Log(DiagnosticCode.ModuleFailure, error); }
    }

    private RuntimeLimits Limits => _policy.Settings.Configuration.Runtime;
    private bool Active(ApiKey key) => !key.Revoked && (key.ExpiresAt is null || key.ExpiresAt > _time.GetUtcNow());
    private ApiKey? Resolve(RegistryCallContext? context)
    {
        if (context is null || context.Owner != _identity) return null;
        return _policy.Settings.Keys.FirstOrDefault(k => k.KeyId == context.Authenticated.KeyId &&
            k.ClientId == context.Authenticated.ClientId && k.Role == context.Authenticated.Role &&
            k.Secret.Matches(context.Authenticated.Secret.Reveal()) && Active(k));
    }
    private bool Allowed(ApiKey key, Entry entry, ToolDescriptor tool) =>
        key.Role != KeyRole.Operator &&
        (tool.Access == ToolAccess.Read || _policy.Settings.Configuration.Modules.WriteEnabled) &&
        key.Scopes.Any(s => s.ModuleId == entry.Descriptor.ModuleId &&
            s.Operation == (tool.Access == ToolAccess.Read ? Operation.Read : Operation.Write)) &&
        (entry.Registration.Module is not TelegramBotModule || _policy.Settings.Configuration.TelegramBot?.SlotForKey(key.KeyId) != null) &&
        (entry.Registration.Module is not IClientToolPolicy policy || policy.AllowsTool(tool.Name, key.ClientId, key.KeyId));
    private bool DependenciesReady(Entry entry) => entry.Descriptor.Dependencies.All(id => _modules[id].Enabled && _modules[id].State == ModuleState.Ready);
    private ExecutionResult Cancelled(Work work)
    {
        if (work.Running && work.Tool.Access == ToolAccess.Write)
            return ExecutionResult.Failure(work.Context.CorrelationId, ToolErrorCode.OUTCOME_UNKNOWN);
        var code = work.ForcedError ?? (_time.GetUtcNow() >= work.Deadline ? ToolErrorCode.TIMEOUT : ToolErrorCode.CANCELLED);
        return ExecutionResult.Failure(work.Context.CorrelationId, code, code is ToolErrorCode.TIMEOUT or ToolErrorCode.RATE_LIMITED,
            reason: code == ToolErrorCode.FORBIDDEN ?
                (work.Entry.Registration.Module as IClientToolPolicy)?.DenialReason(work.Tool.Name) : null);
    }
    private void CancelSafely(Work work)
    {
        // Publish the policy denial before invoking any module-supplied cancellation callbacks.
        lock (_sync) work.Completion.TrySetResult(Cancelled(work));
        _ = CancelCallbacksAsync(work);
    }
    private static async Task CancelCallbacksAsync(Work work)
    {
        try { await work.Cancel.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { } // Callback failures and races with completed/disposed work are contained.
    }
    private static Task<ExecutionResult> Done(string correlation, ToolErrorCode code, bool retryable = false)
        => Task.FromResult(ExecutionResult.Failure(correlation, code, retryable));
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    private static ModuleState ValidState(ModuleState state) => Enum.IsDefined(state) ? state : ModuleState.Faulted;
    private static ToolErrorCode? SafeReason(ToolErrorCode? reason) => reason is { } code && Enum.IsDefined(code) ? code : null;
    private static ExecutionResult ConvertResult(string correlation, ModuleResult? result)
    {
        if (result is null || (result.Data is null ? 0 : 1) + (result.Error is null ? 0 : 1) + (result.ProtocolError is null ? 0 : 1) != 1 ||
            (result.Error is { } invalidError && !Enum.IsDefined(invalidError.Code)) ||
            (result.ProtocolError is { } invalidProtocol && !Enum.IsDefined(invalidProtocol.Code)))
            return ExecutionResult.Failure(correlation, ToolErrorCode.MODULE_UNAVAILABLE, true);
        if (result?.Error is { } error && Enum.IsDefined(error.Code))
            return ExecutionResult.Failure(correlation, error.Code, error.Retryable,
                error.RetryAfterSeconds is >= 0 ? error.RetryAfterSeconds : null, error.Reason);
        if (result?.ProtocolError is { } protocol && Enum.IsDefined(protocol.Code)) return ExecutionResult.Protocol(correlation, protocol.Code);
        if (result?.Data is { ValueKind: not JsonValueKind.Undefined } data)
            return ExecutionResult.Success(correlation, data) with { Jpeg = result.Jpeg, IsPng = result.IsPng };
        return ExecutionResult.Failure(correlation, ToolErrorCode.MODULE_UNAVAILABLE, true);
    }

    private static (Entry[], Dictionary<string, Entry>, Dictionary<string, (Entry, ToolDescriptor)>) Build(IEnumerable<ModuleRegistration> registrations)
    {
        var modules = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var tools = new Dictionary<string, (Entry, ToolDescriptor)>(StringComparer.Ordinal);
        var storageFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var registration in registrations)
        {
            var descriptor = registration?.Module?.Descriptor;
            if (descriptor is null || registration!.IsEnabled is null || !ValidId(descriptor.ModuleId) ||
                descriptor.ContractVersion != 1 || descriptor.Description is null || descriptor.Dependencies.IsDefault ||
                registration.Module.Tools.IsDefault || descriptor.Dependencies.Any(id => !ValidId(id)))
                throw new RegistryRegistrationException(RegistrationError.InvalidDescriptor);
            var entry = new Entry(registration, descriptor);
            if (!modules.TryAdd(descriptor.ModuleId, entry)) throw new RegistryRegistrationException(RegistrationError.DuplicateModule);
            foreach (var tool in registration.Module.Tools)
            {
                if (tool is null || !ValidId(tool.Name) ||
                    !ValidId(tool.StorageFolderName ?? tool.Name) ||
                    !Enum.IsDefined(tool.Access) || !ValidSchema(tool.InputSchema) || !ValidSchema(tool.OutputSchema))
                    throw new RegistryRegistrationException(RegistrationError.InvalidDescriptor);
                if (!tools.TryAdd(tool.Name, (entry, tool))) throw new RegistryRegistrationException(RegistrationError.DuplicateTool);
                if (!storageFolders.Add(tool.StorageFolderName ?? tool.Name))
                    throw new RegistryRegistrationException(RegistrationError.DuplicateTool);
            }
        }
        var ordered = new List<Entry>();
        var visited = new HashSet<string>();
        var visiting = new HashSet<string>();
        void Visit(Entry entry)
        {
            var id = entry.Descriptor.ModuleId;
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new RegistryRegistrationException(RegistrationError.DependencyCycle);
            foreach (var dependency in entry.Descriptor.Dependencies)
            {
                if (!modules.TryGetValue(dependency, out var required)) throw new RegistryRegistrationException(RegistrationError.MissingDependency);
                Visit(required);
            }
            visiting.Remove(id); visited.Add(id); ordered.Add(entry);
        }
        foreach (var entry in modules.Values) Visit(entry);
        return (ordered.ToArray(), modules, tools);
    }
    private static bool ValidId(string? id) => id is not null && Regex.IsMatch(id, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static bool ValidSchema(string? schema)
    {
        try { using var document = JsonDocument.Parse(schema ?? ""); return document.RootElement.ValueKind == JsonValueKind.Object; }
        catch (JsonException) { return false; }
    }

    private sealed class Entry(ModuleRegistration registration, ModuleDescriptor descriptor)
    {
        public readonly ModuleRegistration Registration = registration;
        public readonly ModuleDescriptor Descriptor = descriptor;
        public readonly LinkedList<Work> Queue = new();
        public readonly HashSet<Work> Active = [];
        public bool Enabled, Initialized, Started, NeedsRestart;
        public ModuleState State = ModuleState.Stopped;
        public ToolErrorCode? Reason;
        public DateTimeOffset? LastSuccess;
    }
    private sealed class Work : IDisposable
    {
        public readonly Entry Entry;
        public readonly ToolDescriptor Tool;
        public readonly JsonElement Arguments;
        public readonly RegistryCallContext Context;
        public readonly DateTimeOffset Deadline;
        public readonly CancellationTokenSource Timer, Cancel;
        public readonly TaskCompletionSource<ExecutionResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ActualCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
        public LinkedListNode<Work>? Node;
        public bool Running;
        public ToolErrorCode? ForcedError;
        public Work(Entry entry, ToolDescriptor tool, JsonElement arguments, RegistryCallContext context, DateTimeOffset deadline, TimeProvider time)
        {
            Entry = entry; Tool = tool; Arguments = arguments; Context = context; Deadline = deadline;
            Timer = new CancellationTokenSource(deadline - time.GetUtcNow() is var remaining && remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, time);
            Cancel = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, Timer.Token);
        }
        public void Dispose() { Registration.Unregister(); Cancel.Dispose(); Timer.Dispose(); }
    }
}
