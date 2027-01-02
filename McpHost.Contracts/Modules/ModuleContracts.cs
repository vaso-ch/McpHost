using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpHost.Contracts.Modules;

public enum ModuleState { Disabled, Starting, Ready, Degraded, NeedsAuth, Stopping, Stopped, Faulted, NeedsConfig }
public enum ToolAccess { Read, Write }
public enum CallerRole { SharedApplication, Client, Operator }
public enum ToolErrorCode
{
    MODULE_DISABLED, MODULE_UNAVAILABLE, AUTH_REQUIRED, FORBIDDEN, RATE_LIMITED,
    TIMEOUT, CANCELLED, UPSTREAM_UNAVAILABLE, OUTCOME_UNKNOWN, RESPONSE_TOO_LARGE,
    ENCRYPTED_UNAVAILABLE, NOT_FOUND, INVALID_ARGUMENT
}
public enum ProtocolErrorCode { ParseError = -32700, InvalidParams = -32602 }

public sealed record ModuleDescriptor(string ModuleId, int ContractVersion, string Description, ImmutableArray<string> Dependencies)
{
    public override string ToString() => nameof(ModuleDescriptor);
}
public sealed record ToolDescriptor(string Name, string InputSchema, string OutputSchema, ToolAccess Access,
    string? Description = null, string? StorageFolderName = null)
{
    public string SelfDescription => string.IsNullOrWhiteSpace(Description)
        ? Name.Replace('_', ' ').Replace('.', ' ') : Description;
    public override string ToString() => nameof(ToolDescriptor);
}
public sealed record ModuleStatus(ModuleState State, ToolErrorCode? Reason = null, DateTimeOffset? LastSuccessAt = null)
{
    public override string ToString() => $"Module: {State}";
}
public sealed record ExecutionScope(string ModuleId, ToolAccess Access)
{
    public override string ToString() => nameof(ExecutionScope);
}
public sealed record ExecutionLimits(int PageSize, int MaxPageSize, int MaxResponseBytes);
public sealed record ToolStoragePaths(string PermanentDirectory, string TemporaryDirectory);

// Supplied by the registry, separately from untrusted arguments. Contains no API secret.
public sealed record ModuleExecutionContext(
    string ClientId, string CorrelationId, DateTimeOffset Deadline,
    CancellationToken CancellationToken, long PolicyRevision, CallerRole Role,
    ImmutableArray<ExecutionScope> Scopes, ExecutionLimits Limits, ToolStoragePaths? Storage = null,
    string? KeyId = null)
{
    public override string ToString() => nameof(ModuleExecutionContext);
}

public sealed record BusinessError(ToolErrorCode Code, bool Retryable, int? RetryAfterSeconds = null, string? Reason = null)
{
    public const string JsonSchema = """{"type":"object","properties":{"code":{"type":"string"},"retryable":{"type":"boolean"},"retry_after_seconds":{"type":["integer","null"],"minimum":0},"reason":{"type":["string","null"]}},"required":["code","retryable"],"additionalProperties":false}""";
}
public sealed record ProtocolError(ProtocolErrorCode Code);

public sealed record ModuleResult(JsonElement? Data, BusinessError? Error = null, ProtocolError? ProtocolError = null)
{
    [JsonIgnore] public bool IsPng { get; init; }
    [JsonIgnore] public byte[]? Jpeg { get; init; }
    public static ModuleResult Success(JsonElement data) => new(data.Clone());
    public static ModuleResult Failure(ToolErrorCode code, bool retryable = false, int? retryAfterSeconds = null, string? reason = null)
        => new(null, new(code, retryable, retryAfterSeconds, reason));
    public static ModuleResult InvalidArguments() => new(null, null, new(ProtocolErrorCode.InvalidParams));
    public override string ToString() => Error is { } error ? $"Module result: {error.Code}" : nameof(ModuleResult);
}

public sealed record ExecutionResult(
    [property: JsonPropertyName("correlation_id")] string CorrelationId,
    [property: JsonPropertyName("isError")] bool IsError, JsonElement? Data, BusinessError? Error, ProtocolError? ProtocolError)
{
    [JsonIgnore] public bool IsPng { get; init; }
    [JsonIgnore] public byte[]? Jpeg { get; init; }
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<ToolErrorCode>() }
    };
    public static ExecutionResult Success(string correlationId, JsonElement data) => new(correlationId, false, data.Clone(), null, null);
    public static ExecutionResult Failure(string correlationId, ToolErrorCode code, bool retryable = false, int? retryAfterSeconds = null, string? reason = null)
        => new(correlationId, true, null, new(code, retryable, retryAfterSeconds, reason), null);
    public static ExecutionResult Protocol(string correlationId, ProtocolErrorCode code) => new(correlationId, true, null, null, new(code));
    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
    public override string ToString() => Error is { } error ? $"Execution: {error.Code}" : ProtocolError is not null ? "Execution: protocol error" : "Execution: success";
}

public interface IHostModule : IAsyncDisposable
{
    ModuleDescriptor Descriptor { get; }
    ImmutableArray<ToolDescriptor> Tools { get; }
    Task InitializeAsync(CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    ModuleStatus GetStatus();
    bool ValidateArguments(string toolName, JsonElement arguments);
    Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context);
}
