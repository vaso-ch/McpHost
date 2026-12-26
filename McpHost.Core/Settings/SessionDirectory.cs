using System.Collections.Immutable;
namespace McpHost.Core.Settings;

// Deliberately no transport session ID, token, or session material in this contract.
public sealed record SessionSummary(string ClientId, string KeyId, string State, DateTimeOffset ConnectedAt)
{
    public override string ToString() => nameof(SessionSummary);
}
public interface ISessionDirectory
{
    ImmutableArray<SessionSummary> ListSessions();
}
