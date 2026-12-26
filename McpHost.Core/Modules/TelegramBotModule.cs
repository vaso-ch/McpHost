using System.Collections.Immutable;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Telegram;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

public sealed class TelegramBotModule(TelegramBotManager bot, Func<AppConfiguration> configuration, SettingsService? settings = null) : IHostModule
{
    private sealed record Runtime(TelegramBotManager Manager, TelegramBotReceiver? Receiver);
    private readonly Dictionary<string, Runtime> _running = new(StringComparer.Ordinal);
    private readonly List<Task> _stopping = [];
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private static readonly BotReceiverStatus Stopped = new("stopped", null, "", 0);
    public BotReceiverStatus ReceiverStatus
    {
        get
        {
            lock (_running)
            {
                var states = _running.Values.Select(r => r.Receiver?.Status ?? Stopped).ToArray();
                if (states.Length == 0) return Stopped;
                return new(states.Select(s => s.ReceiverState).Distinct().Count() == 1 ? states[0].ReceiverState : "mixed",
                    states.Max(s => s.LastPollAt), states.FirstOrDefault(s => s.LastErrorCode != "")?.LastErrorCode ?? "",
                    states.Sum(s => s.QueueDepth));
            }
        }
    }
    public void SetHostStart(DateTimeOffset time)
    {
        lock (_running)
        {
            _startedAt = time;
            foreach (var runtime in _running.Values)
                if (runtime.Receiver != null) runtime.Receiver.StartedAt = time;
        }
    }
    public const string ModuleId = "telegram_bot";
    public const string GetMeTool = "telegram_bot_get_me";
    public const string GetStatusTool = "telegram_bot_get_status";
    private volatile ModuleState _state = ModuleState.Stopped;

    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Telegram bot, notifications, decisions and agent replies.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        .. BotToolCatalog.Tools,
        new(GetMeTool,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"id":{"type":"integer"},"username":{"type":["string","null"]},"first_name":{"type":"string"}},"required":["id","username","first_name"],"additionalProperties":false}""",
            ToolAccess.Read, "Get the connected Telegram bot identity without its token."),
        new(GetStatusTool,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"state":{"type":"string"},"configured":{"type":"boolean"},"last_error_code":{"type":"string"},"queue_depth":{"type":"integer"},"webhook_configured":{"type":"object","additionalProperties":{"type":"boolean"}},"receiver_state":{"type":"string"},"last_poll_at":{"type":["string","null"]},"last_success_at":{"type":["string","null"]}},"required":["state","configured","last_error_code","queue_depth","last_success_at"],"additionalProperties":false}""",
            ToolAccess.Read, "Get Telegram bot connection state and safe diagnostics.")
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_running) Refresh(configuration().TelegramBot);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopped;
        lock (_running)
        {
            _state = ModuleState.Stopped;
            foreach (var slot in _running.Keys.ToArray()) Retire(slot);
            stopped = Task.WhenAll(_stopping);
        }
        await stopped.ConfigureAwait(false);
    }

    private void Retire(string slot)
    {
        if (_running.Remove(slot, out var runtime) && runtime.Receiver != null)
            _stopping.Add(runtime.Receiver.DisposeAsync().AsTask());
    }

    // Called under the runtime lock. Only the original single-bot format uses the supplied manager directly.
    private void Refresh(TelegramBotSettings policy)
    {
        _stopping.RemoveAll(t => t.IsCompletedSuccessfully);
        bool valid = SettingsValidation.TelegramBotError(policy, true) == null;
        var slots = valid ? policy.Profiles.Select(p => p.TokenSlot).ToHashSet(StringComparer.Ordinal) : [];
        foreach (var (slot, runtime) in _running.ToArray())
            if (!slots.Contains(slot) || ReferenceEquals(runtime.Manager, bot) != (policy.Bots == null)) Retire(slot);
        _state = valid ? ModuleState.NeedsAuth : ModuleState.NeedsConfig;
        foreach (var slot in slots)
        {
            if (!_running.TryGetValue(slot, out var current))
            {
                var manager = policy.Bots == null ? bot : bot.ForSlot(slot);
                _running[slot] = current = new(manager, settings == null ? null :
                    new TelegramBotReceiver(manager, settings, slot) { StartedAt = _startedAt });
            }
            if (!current.Manager.Configured) continue;
            _state = ModuleState.Ready;
            current.Receiver?.Start();
        }
    }

    public ModuleStatus GetStatus()
    {
        lock (_running)
        {
            if (_state is not (ModuleState.Stopped or ModuleState.Disabled)) Refresh(configuration().TelegramBot);
            return new(_state, _state == ModuleState.NeedsAuth ? ToolErrorCode.AUTH_REQUIRED :
                _state == ModuleState.NeedsConfig ? ToolErrorCode.MODULE_UNAVAILABLE : null,
                _running.Values.Select(r => r.Manager.LastSuccessAt).Max());
        }
    }
    public bool ValidateArguments(string toolName, JsonElement arguments) =>
        BotToolCatalog.Validate(toolName, arguments) || toolName is GetMeTool or GetStatusTool && arguments.ValueKind == JsonValueKind.Object &&
        !arguments.EnumerateObject().Any();

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, arguments)) return ModuleResult.InvalidArguments();
        Runtime? runtime;
        ModuleState lifecycle;
        lock (_running)
        {
            if (_state is ModuleState.Stopped or ModuleState.Disabled) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE);
            var policy = configuration().TelegramBot;
            Refresh(policy);
            lifecycle = _state;
            var slot = policy?.SlotForKey(context.KeyId);
            if (slot == null) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            _running.TryGetValue(slot, out runtime);
        }
        var manager = runtime?.Manager;
        if (manager is { Configured: false }) lifecycle = ModuleState.NeedsAuth;
        if (toolName == GetStatusTool)
        {
            var receiver = runtime?.Receiver?.Status ?? Stopped;
            var delivery = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (lifecycle != ModuleState.NeedsConfig && settings?.StorageDirectory is string root)
            {
                var targets = new AgentWebhookStore(root);
                foreach (var agent in configuration().TelegramBot.Agents)
                {
                    try { delivery[agent.Id] = targets.Configured(agent.Id); }
                    catch (IOException) { delivery[agent.Id] = false; }
                }
            }
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                state = JsonNamingPolicy.SnakeCaseLower.ConvertName(lifecycle.ToString()),
                webhook_configured = delivery,
                configured = manager?.Configured == true,
                last_error_code = receiver.LastErrorCode.Length > 0 ? receiver.LastErrorCode : manager == null || manager.LastError == TelegramApiError.None ? "" : manager.LastError.ToString(),
                queue_depth = receiver.QueueDepth,
                receiver_state = receiver.ReceiverState,
                last_poll_at = receiver.LastPollAt,
                last_success_at = manager?.LastSuccessAt
            }));
        }
        if (manager == null || lifecycle == ModuleState.NeedsConfig) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE);
        if (!manager.Configured) return ModuleResult.Failure(ToolErrorCode.AUTH_REQUIRED);
        if (toolName != GetMeTool)
            return runtime?.Receiver == null ? ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE) :
                await runtime.Receiver.Execute(toolName, arguments, context.CancellationToken).ConfigureAwait(false);
        var result = await manager.GetMeAsync(context.CancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value is null) return ModuleResult.Failure(result.Error switch
        {
            TelegramApiError.SessionRevoked => ToolErrorCode.AUTH_REQUIRED,
            TelegramApiError.Timeout => ToolErrorCode.TIMEOUT,
            TelegramApiError.Cancelled => ToolErrorCode.CANCELLED,
            TelegramApiError.FloodWait => ToolErrorCode.RATE_LIMITED,
            _ => ToolErrorCode.UPSTREAM_UNAVAILABLE
        }, result.Error is TelegramApiError.Timeout or TelegramApiError.FloodWait or TelegramApiError.ApiFailed);
        var me = result.Value;
        return ModuleResult.Success(JsonSerializer.SerializeToElement(new
        {
            id = me.Id,
            username = me.Username,
            first_name = me.FirstName
        }));
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}
