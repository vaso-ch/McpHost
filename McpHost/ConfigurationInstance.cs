using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace McpHost;

/// <summary>Owns the named mutex on one dedicated thread across asynchronous host lifetime.</summary>
public sealed class ConfigurationInstance : IDisposable
{
    private readonly ManualResetEventSlim _ready = new();
    private readonly ManualResetEventSlim _release = new();
    private readonly Thread _owner;
    private bool _acquired;
    private bool _failed;
    private int _disposed;

    private ConfigurationInstance(string name)
    {
        _owner = new Thread(() => Own(name)) { IsBackground = true, Name = "McpHost configuration mutex" };
        _owner.Start();
        _ready.Wait();
    }

    public static ConfigurationInstance? TryAcquire(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string user = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            path = path.ToUpperInvariant();
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.User?.Value ?? user;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "\n" + path)));
        var instance = new ConfigurationInstance((OperatingSystem.IsWindows() ? "Local\\" : "") + "McpHost-" + hash);
        if (instance._acquired) return instance;
        bool failed = instance._failed;
        instance.Dispose();
        if (failed) throw new InvalidOperationException("Configuration lock unavailable.");
        return null;
    }

    private void Own(string name)
    {
        try
        {
            using var mutex = new Mutex(false, name);
            try { _acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { _acquired = true; }
            _ready.Set();
            if (!_acquired) return;
            try { _release.Wait(); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception) { _failed = true; _ready.Set(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _release.Set();
        _owner.Join();
        _ready.Dispose();
        _release.Dispose();
    }
}
