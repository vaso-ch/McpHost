using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace McpHost.Core.Settings;

public sealed record VideoRoot(string Id, string Path);

public sealed record VideoSettings
{
    public ImmutableArray<VideoRoot> Roots { get; init; } = [];
    public string BinDirectory { get; init; } = "";
    public int ImageLimit { get; init; } = 12;
    public int BudgetGeneration { get; init; }
    public int Workers { get; init; } = 4;
    public int Decoders { get; init; } = 1;
    public string BaseUrl { get; init; } = "http://127.0.0.1:13305/v1";
    public string AsrModel { get; init; } = "";
    public string VisionModel { get; init; } = "";
    public string VisionRevision { get; init; } = "";
    public int? AudioStream { get; init; }
    public string ApiKeyEnvironment { get; init; } = "";
    public int TimeoutSeconds { get; init; } = 120;
    public int ModelParallelism { get; init; } = 1;
    public bool LightProfile { get; init; } = true;
    public int VisionLimit { get; init; } = 12;
    public ImmutableArray<string> Languages { get; init; } = ["ru", "auto", "en"];
    public ImmutableDictionary<string, string> Webhooks { get; init; } = ImmutableDictionary<string, string>.Empty;
    // Accept the retired key in strict v1 settings. Never persist it on the next save.
    [JsonInclude, JsonPropertyName("allowRetimingImports")]
    private bool LegacyRetimeSetting { init { } }
    public bool UseProxies { get; init; } = true;
    // Clients share only within an owner-defined group. Default to private projects.
    public ImmutableDictionary<string, string> Groups { get; init; } = ImmutableDictionary<string, string>.Empty;
    internal bool Valid => !Roots.IsDefault && Roots.All(r => r != null && Id(r.Id) &&
        !r.Id.Equals("imports", StringComparison.OrdinalIgnoreCase) && LocalPath(r.Path)) &&
        Roots.DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase).Count() == Roots.Length &&
        (BinDirectory == "" || LocalPath(BinDirectory)) && Workers is >= 1 and <= 5 &&
        Decoders is >= 1 and <= 5 && ImageLimit is >= 0 and <= 10000 && VisionLimit >= 0 &&
        ModelParallelism is >= 1 and <= 4 && TimeoutSeconds is >= 1 and <= 1800 &&
        Groups != null && Groups.All(p => Id(p.Key) && Id(p.Value)) &&
        Webhooks != null && Webhooks.All(p => Id(p.Key) && Id(p.Value)) &&
        !Languages.IsDefaultOrEmpty && Languages.All(Id) && AsrModel != null && VisionModel != null &&
        VisionRevision is { Length: <= 128 } && AudioStream is null or >= 0 &&
        ApiKeyEnvironment != null && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.Host is "localhost" or "127.0.0.1" or "[::1]" &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
    private static bool Id(string? s) => s != null && Regex.IsMatch(s, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z");
    private static bool LocalPath(string? s) => s != null && Regex.IsMatch(s, @"\A[A-Za-z]:[\\/]") &&
        !s[2..].Contains(':') && s.IndexOfAny(Path.GetInvalidPathChars()) < 0;
}
