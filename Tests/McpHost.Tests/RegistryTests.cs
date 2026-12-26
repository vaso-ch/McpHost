using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed class RegistryTests : IDisposable
{
    private const string Marker = "SYNTH_SECRET_MARKER_P1C_01234567890123456789";
    private readonly string _path = Path.Combine(Path.GetTempPath(), "McpHost-P1C-" + Guid.NewGuid().ToString("N"));
    private SettingsService Settings(bool enabled = true, RuntimeLimits? limits = null, TimeProvider? clock = null, ImmutableArray<KeyScope> scopes = default)
    {
        var service = new SettingsService(new SettingsStore(_path), clock);
        var key = SettingsService.GenerateKey(KeyRole.Client, "confirmed-client", scopes.IsDefault ? [new("demo", Operation.Read)] : scopes)
            with { Secret = SecretValue.FromValue(Marker) };
        Assert.True(service.SaveAndApply(new AppSettings
        {
            Keys = [key], Configuration = new() { Modules = new() { Demo = enabled }, Runtime = limits ?? new() }
        }).Success);
        return service;
    }
    private static ModuleRegistry Registry(SettingsService settings, IHostModule? module = null, TimeProvider? clock = null)
        => new(settings, [new(module ?? new DemoReadModule(), f => f.Demo)], clock);
    private static RegistryCallContext Context(ModuleRegistry registry, CancellationToken token = default, DateTimeOffset? deadline = null)
        => registry.Authenticate(Marker, deadline, token)!;
    private static void Error(ExecutionResult result, ToolErrorCode code)
    {
        Assert.True(result.IsError); Assert.Null(result.Data); Assert.Null(result.ProtocolError);
        Assert.Equal(code, result.Error!.Code);
        Assert.False(result.ToString().Contains(Marker, StringComparison.Ordinal));
        Assert.False(Encoding.UTF8.GetString(result.ToJsonBytes()).Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Configured_tool_storage_is_isolated_and_reports_usage()
    {
        var settings = Settings();
        var root = Path.Combine(_path, "chosen-tool-storage");
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Storage = new ToolStorageSettings { RootPath = root } }
        }).Success);
        var stub = new Stub { Execute = (_, context) =>
        {
            Assert.NotNull(context.Storage);
            File.WriteAllBytes(Path.Combine(context.Storage.PermanentDirectory, "saved.bin"), new byte[7]);
            File.WriteAllBytes(Path.Combine(context.Storage.TemporaryDirectory, "scratch.bin"), new byte[3]);
            return Task.FromResult(Success());
        } };
        await using var registry = Registry(settings, stub);
        await registry.InitializeAsync();
        Assert.False((await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry))).IsError);
        var summary = ToolStorageService.ReadSummary(settings);
        Assert.True(summary.Available);
        Assert.Equal(root, summary.RootPath);
        var usage = Assert.Single(summary.Tools);
        Assert.Equal(stub.ToolName, usage.Tool);
        Assert.Equal(7, usage.PermanentBytes);
        Assert.Equal(3, usage.TemporaryBytes);
        Assert.Equal(SettingsError.InvalidConfiguration, SettingsValidation.Validate(settings.Current with
        {
            Configuration = settings.Current.Configuration with
            { Storage = new ToolStorageSettings { RootPath = "relative/path" } }
        }));
    }

    [Fact]
    public void Storage_registration_uses_declared_folder_even_before_first_call()
    {
        var settings = Settings();
        var storage = new ToolStorageService(settings,
            [new ToolDescriptor("demo.custom", "{}", "{}", ToolAccess.Read, StorageFolderName: "custom-data")]);
        Assert.True(storage.EnsureAll());
        var usage = Assert.Single(ToolStorageService.ReadSummary(settings).Tools);
        Assert.Equal("demo.custom", usage.Tool);
        Assert.Equal("custom-data", usage.Folder);
        Assert.True(Directory.Exists(Path.Combine(ToolStorageService.ResolveRoot(settings),
            "custom-data", "permanent")));
        Assert.True(Directory.Exists(Path.Combine(ToolStorageService.ResolveRoot(settings),
            "custom-data", "temporary")));
    }

    [Fact]
    public async Task Demo_flag_defaults_off_persists_and_read_does_not_require_write()
    {
        var store = new SettingsStore(_path);
        Assert.False(store.Load().Settings!.Configuration.Modules.Demo);
        var settings = Settings();
        Assert.True(store.Load().Settings!.Configuration.Modules.Demo);
        Assert.False(settings.Current.Configuration.Modules.WriteEnabled);
        await using var registry = Registry(settings);
        await registry.InitializeAsync();
        var context = Context(registry);
        Assert.Equal(DemoReadModule.ToolName, Assert.Single(registry.ListTools(context)).Name);
        var result = await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context);
        Assert.False(result.IsError);
        Assert.Equal(context.CorrelationId, result.CorrelationId);
        Assert.Equal(50, result.Data!.Value.GetProperty("items").GetArrayLength());
        Assert.Equal(ModuleState.Ready, Assert.Single(registry.GetStatus()).State);
    }

    [Fact]
    public async Task Disable_hides_catalog_and_blocks_known_name_immediately_then_can_reenable()
    {
        var settings = Settings();
        await using var registry = Registry(settings);
        await registry.InitializeAsync();
        var context = Context(registry);
        Assert.Single(registry.ListTools(context));
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with { Modules = new() } }).Success);
        Assert.Empty(registry.ListTools(context));
        Error(await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context), ToolErrorCode.MODULE_DISABLED);
        Assert.Equal(ModuleState.Disabled, Assert.Single(registry.GetStatus()).State);
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with { Modules = new() { Demo = true } } }).Success);
        await registry.RefreshAsync();
        Assert.False((await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context)).IsError);
    }

    [Fact]
    public async Task Scopes_and_revocation_are_rechecked_after_listing()
    {
        var settings = Settings();
        await using var registry = Registry(settings);
        await registry.InitializeAsync();
        var context = Context(registry);
        var key = settings.Desired.Keys[0];
        Assert.Single(registry.ListTools(context));
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [key with { Scopes = [] }] }).Success);
        Assert.Empty(registry.ListTools(context));
        Error(await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context), ToolErrorCode.FORBIDDEN);
        Assert.True(settings.Revoke(key.KeyId).Success);
        Error(await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context), ToolErrorCode.AUTH_REQUIRED);
        Assert.Null(registry.Authenticate(Marker));
        Error(await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", null), ToolErrorCode.AUTH_REQUIRED);
    }

    [Fact]
    public async Task Unavailable_enabled_module_keeps_catalog_and_safe_error()
    {
        var stub = new Stub { Status = ModuleState.Degraded };
        await using var registry = Registry(Settings(), stub);
        await registry.InitializeAsync();
        var context = Context(registry);
        Assert.Single(registry.ListTools(context));
        Error(await registry.ExecuteAsync(stub.ToolName, "{}", context), ToolErrorCode.MODULE_UNAVAILABLE);
        Assert.Equal(ModuleState.Degraded, Assert.Single(registry.GetStatus()).State);
        stub.Status = ModuleState.Ready;
        await registry.RefreshAsync();
        Assert.False((await registry.ExecuteAsync(stub.ToolName, "{}", context)).IsError);
    }

    [Fact]
    public void Duplicate_ids_tool_names_and_dependency_cycles_fail_before_publish()
    {
        var settings = Settings();
        void Reject(RegistrationError error, params IHostModule[] modules)
        {
            var ex = Assert.Throws<RegistryRegistrationException>(() => new ModuleRegistry(settings, modules.Select(m => new ModuleRegistration(m, f => f.Demo))));
            Assert.Equal(error, ex.Error);
            Assert.False(ex.ToString().Contains(Marker, StringComparison.Ordinal));
        }
        Reject(RegistrationError.DuplicateModule, new Stub(), new Stub());
        Reject(RegistrationError.DuplicateTool, new Stub(), new Stub("other", "demo.read"));
        Reject(RegistrationError.DependencyCycle, new Stub("a", "a.read", ["b"]), new Stub("b", "b.read", ["a"]));
        Reject(RegistrationError.MissingDependency, new Stub("a", "a.read", ["missing"]));
    }

    [Fact]
    public async Task Dependencies_initialize_and_start_in_order_and_stop_in_reverse()
    {
        var log = new List<string>();
        var a = new Stub("a", "a.read") { LifecycleLog = log };
        var b = new Stub("b", "b.read", ["a"]) { LifecycleLog = log };
        await using var registry = new ModuleRegistry(Settings(), [new(b, f => f.Demo), new(a, f => f.Demo)]);
        await registry.InitializeAsync();
        Assert.Equal(new[] { "init:a", "start:a", "init:b", "start:b" }, log);
        await registry.StopAsync();
        Assert.Equal(new[] { "stop:b", "stop:a" }, log.Skip(4));
        Assert.All(registry.GetStatus(), s => Assert.Equal(ModuleState.Stopped, s.State));
    }

    [Fact]
    public async Task Pagination_clamps_and_visits_all_items_without_loss()
    {
        await using var registry = Registry(Settings());
        await registry.InitializeAsync();
        var context = Context(registry);
        string? cursor = null;
        var ids = new List<string>();
        do
        {
            var args = cursor is null ? "{\"limit\":100000}" : JsonSerializer.Serialize(new { limit = 100000, cursor });
            var result = await registry.ExecuteAsync(DemoReadModule.ToolName, args, context);
            Assert.False(result.IsError);
            Assert.True(result.ToJsonBytes().Length <= 1048576);
            var data = result.Data!.Value;
            var items = data.GetProperty("items");
            Assert.InRange(items.GetArrayLength(), 1, 100);
            ids.AddRange(items.EnumerateArray().Select(i => i.GetProperty("id").GetString()!));
            cursor = data.GetProperty("next_cursor").GetString();
            Assert.Equal(cursor is null, data.GetProperty("complete").GetBoolean());
        } while (cursor is not null);
        Assert.Equal(DemoReadModule.ItemCount, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal("demo-0001", ids[0]); Assert.Equal("demo-0237", ids[^1]);
        var first = await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context);
        var again = await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context);
        Assert.Equal(first.Data!.Value.GetRawText(), again.Data!.Value.GetRawText());
    }

    [Fact]
    public async Task Small_response_budget_returns_smaller_page_with_cursor()
    {
        await using var registry = Registry(Settings(limits: new() { MaxMessageBytes = 256 }));
        await registry.InitializeAsync();
        var result = await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", Context(registry));
        Assert.False(result.IsError);
        Assert.True(result.ToJsonBytes().Length <= 256);
        Assert.InRange(result.Data!.Value.GetProperty("items").GetArrayLength(), 1, 49);
        Assert.NotNull(result.Data.Value.GetProperty("next_cursor").GetString());
    }

    [Fact]
    public async Task Oversized_single_item_is_an_explicit_safe_error()
    {
        var stub = new Stub { Execute = (_, _) => Task.FromResult(ModuleResult.Success(JsonSerializer.SerializeToElement(new { item = new string('x', 1048576) }))) };
        await using var registry = Registry(Settings(), stub);
        await registry.InitializeAsync();
        var result = await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry));
        Error(result, ToolErrorCode.RESPONSE_TOO_LARGE);
        Assert.True(result.ToJsonBytes().Length < 256);
    }

    [Theory]
    [InlineData("{", ProtocolErrorCode.ParseError)]
    [InlineData("[]", ProtocolErrorCode.InvalidParams)]
    [InlineData("{\"limit\":0}", ProtocolErrorCode.InvalidParams)]
    [InlineData("{\"limit\":\"wrong\"}", ProtocolErrorCode.InvalidParams)]
    [InlineData("{\"cursor\":\"invalid\"}", ProtocolErrorCode.InvalidParams)]
    [InlineData("{\"limit\":1,\"limit\":2}", ProtocolErrorCode.InvalidParams)]
    [InlineData("{\"client_id\":\"spoofed\"}", ProtocolErrorCode.InvalidParams)]
    public async Task Invalid_arguments_are_protocol_errors_not_business_errors(string arguments, ProtocolErrorCode error)
    {
        await using var registry = Registry(Settings());
        await registry.InitializeAsync();
        var result = await registry.ExecuteAsync(DemoReadModule.ToolName, arguments, Context(registry));
        Assert.True(result.IsError); Assert.Null(result.Error);
        Assert.Equal(error, result.ProtocolError!.Code);
    }

    [Fact]
    public async Task Trusted_context_comes_from_authentication_not_argument_fields()
    {
        ModuleExecutionContext? observed = null;
        var stub = new Stub { Execute = (args, context) => { observed = context; return Task.FromResult(ModuleResult.Success(JsonSerializer.SerializeToElement(new { ok = true }))); } };
        var settings = Settings();
        await using var registry = Registry(settings, stub);
        await registry.InitializeAsync();
        var context = Context(registry);
        var result = await registry.ExecuteAsync(stub.ToolName,
            JsonSerializer.Serialize(new { client_id = Marker, correlation_id = Marker, scopes = new[] { "host:admin" }, policy_revision = -1 }), context);
        Assert.False(result.IsError);
        Assert.Equal("confirmed-client", observed!.ClientId);
        Assert.Equal(context.CorrelationId, observed.CorrelationId);
        Assert.Equal(settings.Capture().Revision, observed.PolicyRevision);
        Assert.Equal(CallerRole.Client, observed.Role);
        Assert.Equal(ToolAccess.Read, Assert.Single(observed.Scopes).Access);
        Assert.False(observed.ToString().Contains(Marker, StringComparison.Ordinal));
        Assert.False(context.ToString().Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mid_execution_cancellation_and_precancel_are_observable()
    {
        var entered = Signal();
        var stub = new Stub { Execute = async (_, c) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, c.CancellationToken); return Success(); } };
        await using var registry = Registry(Settings(), stub);
        await registry.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        var context = Context(registry, cancel.Token);
        var running = registry.ExecuteAsync(stub.ToolName, "{}", context);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(registry.GetStatus());
        cancel.Cancel();
        Error(await running.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.CANCELLED);
        Error(await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry, cancel.Token)), ToolErrorCode.CANCELLED);
    }

    [Fact]
    public async Task Deadline_uses_injected_time_and_past_deadline_fails_without_execution()
    {
        var clock = new ManualClock();
        var entered = Signal();
        var stub = new Stub { Execute = async (_, c) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, c.CancellationToken); return Success(); } };
        await using var registry = Registry(Settings(clock: clock), stub, clock);
        await registry.InitializeAsync();
        Error(await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry, deadline: clock.GetUtcNow().AddSeconds(-1))), ToolErrorCode.TIMEOUT);
        var running = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(30));
        Error(await running.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.TIMEOUT);
    }

    [Fact]
    public async Task Queue_overflow_is_bounded_and_disable_cancels_pending_and_active()
    {
        var entered = Signal();
        var stub = new Stub { Execute = async (_, c) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, c.CancellationToken); return Success(); } };
        var settings = Settings(limits: new() { Parallelism = 1, QueueCapacity = 1 });
        await using var registry = Registry(settings, stub);
        await registry.InitializeAsync();
        var context = Context(registry);
        var first = registry.ExecuteAsync(stub.ToolName, "{}", context);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = registry.ExecuteAsync(stub.ToolName, "{}", context);
        Assert.Equal(1, Assert.Single(registry.GetStatus()).PendingCalls);
        Error(await registry.ExecuteAsync(stub.ToolName, "{}", context), ToolErrorCode.RATE_LIMITED);
        Assert.True(settings.SaveAndApply(settings.Desired with { Configuration = settings.Desired.Configuration with { Modules = new() } }).Success);
        Error(await first.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.MODULE_DISABLED);
        Error(await second.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.MODULE_DISABLED);
        Assert.Equal(0, Assert.Single(registry.GetStatus()).PendingCalls);
    }

    [Fact]
    public async Task Ignored_cancellation_keeps_slot_until_module_actually_finishes()
    {
        var entered = Signal(); var release = Signal();
        var stub = new Stub { Execute = async (_, _) => { entered.TrySetResult(); await release.Task; return Success(); } };
        await using var registry = Registry(Settings(limits: new() { Parallelism = 1, QueueCapacity = 1 }), stub);
        await registry.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        var first = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry, cancel.Token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            Error(await first.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.CANCELLED);
            var second = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry));
            Assert.Equal(1, Assert.Single(registry.GetStatus()).ActiveCalls);
            Assert.Equal(1, Assert.Single(registry.GetStatus()).PendingCalls);
            Error(await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry)), ToolErrorCode.RATE_LIMITED);
            release.TrySetResult();
            Assert.False((await second.WaitAsync(TimeSpan.FromSeconds(5))).IsError);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Global_parallelism_applies_across_modules_without_holding_registry_lock()
    {
        using var gate = new SemaphoreSlim(0);
        int active = 0, peak = 0;
        var saturated = Signal();
        async Task<ModuleResult> Execute(JsonElement args, ModuleExecutionContext context)
        {
            var count = Interlocked.Increment(ref active);
            int old;
            do { old = Volatile.Read(ref peak); } while (count > old && Interlocked.CompareExchange(ref peak, count, old) != old);
            if (count == 2) saturated.TrySetResult();
            try { await gate.WaitAsync(context.CancellationToken); return Success(); }
            finally { Interlocked.Decrement(ref active); }
        }
        var a = new Stub("a", "a.read") { Execute = Execute };
        var b = new Stub("b", "b.read") { Execute = Execute };
        var settings = Settings(limits: new() { Parallelism = 2, QueueCapacity = 20 }, scopes: [new("a", Operation.Read), new("b", Operation.Read)]);
        await using var registry = new ModuleRegistry(settings, [new(a, f => f.Demo), new(b, f => f.Demo)]);
        await registry.InitializeAsync();
        var context = Context(registry);
        var calls = Enumerable.Range(0, 12).Select(i => registry.ExecuteAsync(i % 2 == 0 ? "a.read" : "b.read", "{}", context)).ToArray();
        await saturated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, registry.ListTools(context).Length);
        Assert.Equal(2, registry.GetStatus().Sum(s => s.ActiveCalls));
        gate.Release(12);
        var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, r => Assert.False(r.IsError));
        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task Module_exception_is_sanitized_and_other_modules_remain_usable()
    {
        var broken = new Stub("broken", "broken.read") { Execute = (_, _) => throw new InvalidOperationException(Marker) };
        var settings = Settings(scopes: [new("broken", Operation.Read), new("demo", Operation.Read)]);
        await using var registry = new ModuleRegistry(settings, [new(broken, f => f.Demo), new(new DemoReadModule(), f => f.Demo)]);
        await registry.InitializeAsync();
        var context = Context(registry);
        Error(await registry.ExecuteAsync("broken.read", "{}", context), ToolErrorCode.MODULE_UNAVAILABLE);
        Assert.False((await registry.ExecuteAsync(DemoReadModule.ToolName, "{}", context)).IsError);
    }

    [Fact]
    public void Response_limit_must_fit_a_safe_error_envelope()
    {
        Assert.Equal(SettingsError.InvalidConfiguration, SettingsValidation.Validate(new() { Configuration = new() { Runtime = new() { MaxMessageBytes = 255 } } }));
    }

    [Fact]
    public async Task Shared_key_needs_explicit_read_scope_and_context_belongs_to_registry()
    {
        var settings = Settings();
        var shared = SettingsService.GenerateKey(KeyRole.SharedApplication, scopes: [new("demo", Operation.Read)])
            with { Secret = SecretValue.FromValue(Marker) };
        var op = SettingsService.GenerateKey(KeyRole.Operator);
        Assert.True(settings.SaveAndApply(settings.Desired with { Keys = [shared, op] }).Success);
        await using var registry = Registry(settings);
        await using var other = Registry(settings);
        await registry.InitializeAsync();
        await other.InitializeAsync();
        var context = Context(registry);
        Assert.Single(registry.ListTools(context));
        Assert.Null(registry.Authenticate(op.Secret.Reveal()));
        Error(await other.ExecuteAsync(DemoReadModule.ToolName, "{}", context), ToolErrorCode.AUTH_REQUIRED);
    }

    [Fact]
    public async Task Cancelling_a_queued_call_reclaims_pending_capacity()
    {
        var entered = Signal(); var release = Signal();
        var stub = new Stub { Execute = async (_, c) => { entered.TrySetResult(); await release.Task.WaitAsync(c.CancellationToken); return Success(); } };
        await using var registry = Registry(Settings(limits: new() { Parallelism = 1, QueueCapacity = 1 }), stub);
        await registry.InitializeAsync();
        var first = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancellation = new CancellationTokenSource();
            var pending = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry, cancellation.Token));
            cancellation.Cancel();
            Error(await pending.WaitAsync(TimeSpan.FromSeconds(5)), ToolErrorCode.CANCELLED);
            Assert.Equal(0, Assert.Single(registry.GetStatus()).PendingCalls);
            var replacement = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry));
            release.TrySetResult();
            Assert.False((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsError);
            Assert.False((await replacement.WaitAsync(TimeSpan.FromSeconds(5))).IsError);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Demo_observes_cancellation_between_items_without_sleep()
    {
        await using var demo = new DemoReadModule();
        await demo.InitializeAsync(CancellationToken.None);
        await demo.StartAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var context = new ModuleExecutionContext("confirmed-client", Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow.AddSeconds(30), cancel.Token, 1, CallerRole.Client,
            [new("demo", ToolAccess.Read)], new(50, 100, 1048576));
        var paused = new PausedContext();
        var previous = SynchronizationContext.Current;
        Task<ModuleResult> work;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            work = demo.ExecuteAsync(DemoReadModule.ToolName, JsonSerializer.SerializeToElement(new { limit = 100 }), context);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.False(work.IsCompleted);
        cancel.Cancel();
        paused.Resume();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
    }

    [Fact]
    public async Task Failed_start_becomes_faulted_without_exposing_exception()
    {
        var stub = new Stub { FailStart = true };
        await using var registry = Registry(Settings(), stub);
        await registry.InitializeAsync();
        var status = Assert.Single(registry.GetStatus());
        Assert.Equal(ModuleState.Faulted, status.State);
        Assert.False(status.ToString().Contains(Marker, StringComparison.Ordinal));
        Error(await registry.ExecuteAsync(stub.ToolName, "{}", Context(registry)), ToolErrorCode.MODULE_UNAVAILABLE);
    }

    private sealed class PausedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public override void Post(SendOrPostCallback callback, object? state) => _callbacks.Enqueue((callback, state));
        public void Resume() { while (_callbacks.TryDequeue(out var queued)) queued.Callback(queued.State); }
    }

    [Fact]
    public async Task Running_write_cancellation_reports_unknown_outcome()
    {
        var settings = Settings(scopes: [new("demo", Operation.Write)]);
        Assert.True(settings.SaveAndApply(settings.Desired with
        {
            Configuration = settings.Desired.Configuration with
            { Modules = settings.Desired.Configuration.Modules with { WriteEnabled = true } }
        }).Success);
        var entered = Signal();
        var stub = new Stub(name: "demo.write", access: ToolAccess.Write)
        {
            Execute = async (_, context) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                return Success();
            }
        };
        await using var registry = Registry(settings, stub);
        await registry.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        var pending = registry.ExecuteAsync(stub.ToolName, "{}", Context(registry, cancellation.Token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Error(await pending, ToolErrorCode.OUTCOME_UNKNOWN);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ModuleResult Success() => ModuleResult.Success(JsonSerializer.SerializeToElement(new { ok = true }));
    private sealed class Stub(string id = "demo", string name = "demo.read", ImmutableArray<string> dependencies = default,
        ToolAccess access = ToolAccess.Read) : IHostModule
    {
        public string ToolName => name;
        public ModuleState Status { get; set; } = ModuleState.Ready;
        public List<string>? LifecycleLog { get; init; }
        public bool FailStart { get; init; }
        public Func<JsonElement, ModuleExecutionContext, Task<ModuleResult>> Execute { get; init; } = (_, _) => Task.FromResult(Success());
        public ModuleDescriptor Descriptor { get; } = new(id, 1, "Synthetic test module", dependencies.IsDefault ? [] : dependencies);
        public ImmutableArray<ToolDescriptor> Tools { get; } = [new(name, "{\"type\":\"object\"}", "{\"type\":\"object\"}", access)];
        public Task InitializeAsync(CancellationToken token) { LifecycleLog?.Add("init:" + id); return Task.CompletedTask; }
        public Task StartAsync(CancellationToken token) { if (FailStart) throw new InvalidOperationException(Marker); LifecycleLog?.Add("start:" + id); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken token) { LifecycleLog?.Add("stop:" + id); return Task.CompletedTask; }
        public ModuleStatus GetStatus() => new(Status);
        public bool ValidateArguments(string name, JsonElement arguments) => true;
        public Task<ModuleResult> ExecuteAsync(string name, JsonElement arguments, ModuleExecutionContext context) => Execute(arguments, context);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _sync = new();
        private DateTimeOffset _now = new(2026, 9, 27, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() { lock (_sync) return _now; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync) { var timer = new ManualTimer(this, callback, state); timer.Change(dueTime, period); _timers.Add(timer); return timer; }
        }
        public void Advance(TimeSpan elapsed)
        {
            ManualTimer[] due;
            lock (_sync) { _now += elapsed; due = _timers.Where(t => t.Due <= _now).ToArray(); foreach (var timer in due) timer.Due = DateTimeOffset.MaxValue; }
            foreach (var timer in due) timer.Fire();
        }
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due = DateTimeOffset.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period) { lock (clock._sync) Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock._now + dueTime; return true; }
            public void Fire() => callback(state);
            public void Dispose() { lock (clock._sync) Due = DateTimeOffset.MaxValue; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    public void Dispose()
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(_path);
        if (target.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(target).StartsWith("McpHost-P1C-", StringComparison.Ordinal) && Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }
}
