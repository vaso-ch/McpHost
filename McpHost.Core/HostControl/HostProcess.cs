using McpHost.Core.Diagnostics;
using System.Diagnostics;

namespace McpHost.Core.HostControl;

public interface IHostProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    string FailureMessage { get; }
}
public interface IHostProcessRunner { IHostProcess? Start(string? configurationDirectory); }

public sealed class HostProcessRunner(string baseDirectory) : IHostProcessRunner
{
    public static string? Discover(string baseDirectory)
    {
        var candidates = new List<string> { baseDirectory, Path.Combine(baseDirectory, "host") };
        // Development layout: Tray/bin/<configuration>/net10.0-windows -> Host/bin/<configuration>/net10.0.
        var configuration = new DirectoryInfo(baseDirectory).Parent?.Name;
        if (configuration is "Debug" or "Release")
            for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "McpHost.slnx")))
                {
                    candidates.Add(Path.Combine(directory.FullName, "McpHost", "bin", configuration, "net10.0"));
                    break;
                }
        foreach (var candidate in candidates)
            if (File.Exists(Path.Combine(candidate, "McpHost.dll")) && File.Exists(Path.Combine(candidate, "McpHost.runtimeconfig.json")))
                return Path.Combine(candidate, File.Exists(Path.Combine(candidate, "McpHost.exe")) ? "McpHost.exe" : "McpHost.dll");
        return null;
    }
    public IHostProcess? Start(string? configurationDirectory)
    {
        var executable = Discover(baseDirectory);
        if (executable is null) return null;
        var info = new ProcessStartInfo
        {
            FileName = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        if (executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(executable);
        if (configurationDirectory is not null) { info.ArgumentList.Add("--config-path"); info.ArgumentList.Add(configurationDirectory); }
        return Process.Start(info) is { } process ? new TrackedProcess(process) : null;
    }
    public static string SafeFailure(string diagnostic) => new SecretSanitizer().Text(diagnostic) switch
    {
        var s when s.Contains("Another host instance already owns", StringComparison.Ordinal) => "Another host instance owns this configuration. No second host was started.",
        var s when s.Contains("loopback port is occupied or unavailable", StringComparison.Ordinal) => "The configured port is occupied or unavailable. No alternate port was selected.",
        var s when s.Contains("Settings could not be loaded", StringComparison.Ordinal) || s.Contains("application API key is required", StringComparison.Ordinal) => "Host settings could not be loaded or an application key is missing. Check Settings.",
        var s when s.Contains("instance lock could not be acquired", StringComparison.Ordinal) => "The host configuration lock is unavailable.",
        _ => "The host exited before becoming ready. Check settings and port availability."
    };
    private sealed class TrackedProcess : IHostProcess
    {
        private readonly Process _process;
        private readonly Task _drain;
        private string _failure = SafeFailure("");
        private int _disposed;
        public TrackedProcess(Process process)
        {
            _process = process;
            Id = process.Id;
            _drain = Task.WhenAll(Drain(process.StandardError, true), Drain(process.StandardOutput, false));
        }
        public int Id { get; }
        public bool HasExited => _process.HasExited;
        public string FailureMessage => Volatile.Read(ref _failure);
        private async Task Drain(StreamReader reader, bool classify)
        {
            var buffer = new char[512];
            string tail = "";
            try
            {
                while (true)
                {
                    int count = await reader.ReadAsync(buffer);
                    if (count == 0) return;
                    if (!classify) continue;
                    var text = tail + new string(buffer, 0, count);
                    var safe = SafeFailure(text);
                    if (safe != SafeFailure("")) Volatile.Write(ref _failure, safe);
                    tail = text.Length > 256 ? text[^256..] : text;
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Detach only. Keep draining pipes until exit; never Kill, including on tray exit or timeout.
            _ = ReleaseAsync();
        }
        private async Task ReleaseAsync()
        {
            await _drain;
            await _process.WaitForExitAsync();
            _process.Dispose();
        }
    }
}
