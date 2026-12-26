using System.Text.Json.Serialization;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

// Optional extra restriction applied to discovery, admission and live policy changes.
internal interface IClientToolPolicy
{
    bool AllowsTool(string toolName, string clientId, string? keyId);
    string? DenialReason(string toolName);
}

// Both the instance and flag selector come from trusted composition-root code only.
public sealed record ModuleRegistration(IHostModule Module, Func<ModuleFlags, bool> IsEnabled)
{
    public override string ToString() => nameof(ModuleRegistration);
}
public enum RegistrationError { InvalidDescriptor, DuplicateModule, DuplicateTool, MissingDependency, DependencyCycle }
public sealed class RegistryRegistrationException(RegistrationError error) : Exception($"Registry registration failed: {error}.")
{
    public RegistrationError Error { get; } = error;
}
public sealed record RegistryModuleStatus(string ModuleId, ModuleState State, ToolErrorCode? Reason,
    DateTimeOffset? LastSuccessAt, int PendingCalls, int ActiveCalls, long PolicyRevision)
{
    public override string ToString() => $"Registry module: {State}";
}

public sealed class RegistryCallContext
{
    internal RegistryCallContext(Guid owner, ApiKey authenticated, string correlationId,
        DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        Owner = owner; Authenticated = authenticated; CorrelationId = correlationId;
        Deadline = deadline; CancellationToken = cancellationToken;
    }
    internal Guid Owner { get; }
    internal ApiKey Authenticated { get; }
    public string CorrelationId { get; }
    public DateTimeOffset Deadline { get; }
    [JsonIgnore] public CancellationToken CancellationToken { get; }
    public override string ToString() => nameof(RegistryCallContext);
}
