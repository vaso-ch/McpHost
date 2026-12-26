using McpHost.Core.Diagnostics;
using McpHost.Core.Settings;

namespace McpHost.StdioShim;

public static class ShimApplication
{
    public static async Task<int> RunAsync(string[] args, Stream input, Stream output, TextWriter diagnostics,
        CancellationToken cancellationToken = default)
    {
        string? directory = null;
        string? keyId = null;
        var hub = new DiagnosticsHub(null);
        if (args.Length % 2 != 0 || args.Length > 4)
        {
            hub.Stderr(diagnostics, "McpHost.StdioShim accepts only --config-path and --key-id. Secret arguments are not accepted.");
            return 2;
        }
        for (var index = 0; index < args.Length; index += 2)
        {
            var option = args[index];
            var value = args[index + 1];
            if (option == "--config-path" && directory is null && !string.IsNullOrWhiteSpace(value) &&
                !value.StartsWith("--", StringComparison.Ordinal)) directory = value;
            else if (option == "--key-id" && keyId is null && ValidKeyId(value)) keyId = value;
            else
            {
                hub.Stderr(diagnostics, "McpHost.StdioShim accepts only --config-path and --key-id. Secret arguments are not accepted.");
                return 2;
            }
        }
        try
        {
            var store = new SettingsStore(directory);
            hub = store.Diagnostics;
            var settings = new SettingsService(store);
            var loaded = settings.Reload();
            // The shared store uses an exclusive file lock, including reads. Concurrent shim
            // startups may briefly collide; only this local read gets a bounded retry.
            for (int attempt = 0; !loaded.Success && loaded.Error == SettingsError.StorageUnavailable && attempt < 10; attempt++)
            {
                await Task.Delay(50, cancellationToken);
                loaded = settings.Reload();
            }
            if (!loaded.Success)
            {
                hub.Stderr(diagnostics, $"McpHost.StdioShim: settings could not be loaded ({loaded.Error}). Reconfigure local app settings or rebuild the shim with the tray.");
                return 1;
            }
            using var bridge = new StdioBridge(settings, keyId);
            return await bridge.RunAsync(input, output, diagnostics, cancellationToken);
        }
        catch (Exception)
        {
            hub.Stderr(diagnostics, "McpHost.StdioShim: valid loopback settings and an active permitted key are required.");
            return 1;
        }
    }

    private static bool ValidKeyId(string value) => value.Length is >= 1 and <= 64 &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.Skip(1).All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');
}
