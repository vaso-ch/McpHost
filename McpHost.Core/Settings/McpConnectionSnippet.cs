using System.Text.Json;

namespace McpHost.Core.Settings;

/// <summary>Connection details for a local Streamable HTTP MCP client.</summary>
public static class McpConnectionSnippet
{
    public static string? DiscoverShim(string baseDirectory)
    {
        var candidates = new List<string> { Path.Combine(baseDirectory, "shim") };
        var configuration = new DirectoryInfo(baseDirectory).Parent?.Name;
        if (configuration is "Debug" or "Release")
            for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "McpHost.slnx")))
                {
                    candidates.Add(Path.Combine(directory.FullName, "McpHost.StdioShim", "bin", configuration, "net10.0"));
                    break;
                }
        foreach (var candidate in candidates)
        {
            var exe = Path.Combine(candidate, "McpHost.StdioShim.exe");
            if (File.Exists(exe) && File.Exists(Path.Combine(candidate, "McpHost.StdioShim.dll")) &&
                File.Exists(Path.Combine(candidate, "McpHost.StdioShim.runtimeconfig.json")))
                return Path.GetFullPath(exe);
        }
        return null;
    }

    public static string HermesMcpJson(string shimExecutable, string? settingsDirectory)
    {
        var arguments = settingsDirectory is null ? Array.Empty<string>() : new[] { "--config-path", settingsDirectory };
        return HermesJson(shimExecutable, arguments);
    }

    public static ApiKey[] ActiveHermesKeys(AppSettings settings, DateTimeOffset now) =>
        settings.Keys.Where(key => (key.Role is KeyRole.Client or KeyRole.SharedApplication) && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > now))
            .OrderBy(key => key.Role == KeyRole.SharedApplication ? 0 : 1)
            .ThenBy(key => key.ClientId, StringComparer.Ordinal).ToArray();

    public static string HermesMcpJson(string shimExecutable, string? settingsDirectory,
        AppSettings settings, ApiKey key, DateTimeOffset now)
    {
        var selected = ActiveHermesKeys(settings, now).FirstOrDefault(candidate => candidate.KeyId == key.KeyId)
            ?? throw new InvalidOperationException("An active non-operator key is required.");
        var arguments = settingsDirectory is null ? new[] { "--key-id", selected.KeyId }
            : new[] { "--config-path", settingsDirectory, "--key-id", selected.KeyId };
        return HermesJson(shimExecutable, arguments);
    }

    private static string HermesJson(string shimExecutable, string[] arguments)
    {
        return JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcphost"] = new { command = Path.GetFullPath(shimExecutable), args = arguments }
            }
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static ApiKey[] ActiveClientKeys(AppSettings settings, DateTimeOffset now) =>
        settings.Keys.Where(key => key.Role == KeyRole.Client && !key.Revoked &&
            (key.ExpiresAt is null || key.ExpiresAt > now))
            .OrderBy(key => key.ClientId, StringComparer.Ordinal).ToArray();

    public static string Url(HostSettings host, int port) =>
        $"http://127.0.0.1:{port}{host.Path}";

    public static string Json(AppSettings settings, int port, ApiKey key, DateTimeOffset now)
    {
        var selected = ActiveClientKeys(settings, now).FirstOrDefault(candidate => candidate.KeyId == key.KeyId)
            ?? throw new InvalidOperationException("An active client key is required.");
        return JsonSerializer.Serialize(new
        {
            url = Url(settings.Configuration.Host, port),
            headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + selected.Secret.Reveal() }
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}
