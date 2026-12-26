using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

/// <summary>DPAPI is mandatory here, regardless of the MCP key protection preference.</summary>
public sealed class TelegramStore
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _directory;
    private readonly ISecretProtector _protector;
    public TelegramStore(string? directory = null, ISecretProtector? protector = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (directory is null && string.IsNullOrEmpty(local)) throw new IOException("Local application data unavailable.");
        _directory = Path.GetFullPath(directory ?? Path.Combine(local, "McpHost", "Telegram"));
        if (_directory == Path.GetPathRoot(_directory)) throw new IOException("Invalid storage directory.");
        _protector = protector ?? new CurrentUserDpapiProtector();
    }

    // Hold this lease for the entire client lifetime, including disposal and logout.
    public IDisposable Acquire()
    {
        StorePermissions.PrepareDirectory(_directory);
        var path = Path.Combine(_directory, "session.lock");
        StorePermissions.ProtectFile(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public TelegramSettings? LoadSettings()
    {
        var bytes = Read("settings.dpapi");
        if (bytes is null) return null;
        try
        {
            var value = JsonSerializer.Deserialize<StoredSettings>(bytes) ?? throw new CryptographicException();
            var result = new TelegramSettings { ApiId = value.ApiId, ApiHash = SecretValue.FromValue(value.ApiHash),
                Phone = SecretValue.FromValue(value.Phone), RestoreOnStartup = value.RestoreOnStartup };
            if (value.Version != 1 || !result.IsValid) throw new CryptographicException();
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void SaveSettings(TelegramSettings settings)
    {
        if (!settings.IsValid) throw new ArgumentException("Invalid Telegram settings.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StoredSettings(1, settings.ApiId,
            settings.ApiHash.Reveal(), settings.Phone.Reveal(), settings.RestoreOnStartup));
        try { Write("settings.dpapi", bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public ProtectedTelegramSession OpenSession() => new(this, Read("session.dpapi"));
    internal void SaveSession(byte[] bytes) => Write("session.dpapi", bytes);
    public bool HasSession { get { var path = Path.Combine(_directory, "session.dpapi"); StorePermissions.RejectLink(path); return File.Exists(path); } }
    public void ClearSession()
    {
        foreach (var name in new[] { "session.dpapi", "session.dpapi.tmp" })
        {
            var path = Path.Combine(_directory, name);
            StorePermissions.RejectLink(path);
            File.Delete(path);
        }
    }

    // Sent IDs, not message contents, disambiguate writes made by clients of this host after a restart.
    private sealed record HostSends(int Through, HashSet<int> Ids);
    private readonly object _sentLock = new();
    private readonly Dictionary<string, HostSends> _sent = [];
    private static string OriginFile(long account, TelegramPeer peer) => "sent-" +
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { account, peer }))) + ".dpapi";

    private HostSends LoadSends(string name)
    {
        if (_sent.TryGetValue(name, out var known)) return known;
        var bytes = Read(name);
        if (bytes is null) return _sent[name] = new(0, []);
        try { return _sent[name] = JsonSerializer.Deserialize<HostSends>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void RememberHostSend(long account, TelegramPeer peer, int id)
    {
        lock (_sentLock)
        {
            var file = OriginFile(account, peer);
            var sent = LoadSends(file);
            if (id <= sent.Through || !sent.Ids.Add(id)) return;
            if (sent.Ids.Count > 8192)
            {
                // Treat older, compacted IDs as unverified rather than elevating them to owner.
                int cutoff = sent.Ids.Order().ElementAt(4095);
                sent.Ids.RemoveWhere(i => i <= cutoff);
                _sent[file] = sent = sent with { Through = cutoff };
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(sent);
            try { Write(file, bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    internal bool SentByHost(long account, TelegramPeer peer, int id)
    {
        lock (_sentLock)
        {
            var sent = LoadSends(OriginFile(account, peer));
            return id <= sent.Through || sent.Ids.Contains(id);
        }
    }

    private byte[]? Read(string name)
    {
        var path = Path.Combine(_directory, name);
        StorePermissions.ProtectFile(path);
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaxBytes) throw new IOException("Protected data exceeds limit.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return _protector.Unprotect(bytes);
    }

    private void Write(string name, byte[] bytes)
    {
        if (bytes.Length > MaxBytes / 2) throw new IOException("Protected data exceeds limit.");
        var encrypted = _protector.Protect(bytes); // Never open a file before encryption succeeds.
        var path = Path.Combine(_directory, name);
        StorePermissions.ProtectFile(path);
        var temporary = Path.Combine(_directory, name + ".tmp");
        StorePermissions.RejectLink(temporary);
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                StorePermissions.ProtectFile(temporary);
                file.Write(encrypted);
                file.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed record StoredSettings(int Version, int ApiId, string ApiHash, string Phone, bool RestoreOnStartup)
    {
        public override string ToString() => "TelegramSettings [REDACTED]";
    }
}

// WTelegram reads once, then writes complete snapshots; Position/SetLength are advisory.
// Latch failures because WTelegram catches exceptions from session writes internally.
public sealed class ProtectedTelegramSession : MemoryStream
{
    private readonly TelegramStore _store;
    private readonly byte[] _initial;
    private bool _stopped;
    private volatile bool _persistenceFailed;
    public bool PersistenceFailed => _persistenceFailed;
    public event Action? Failed;
    internal ProtectedTelegramSession(TelegramStore store, byte[]? initial) : base(initial ?? [])
    { _store = store; _initial = initial ?? []; }
    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (this)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(ProtectedTelegramSession));
            var snapshot = buffer.AsSpan(offset, count).ToArray();
            try { _store.SaveSession(snapshot); }
            catch
            {
                _persistenceFailed = true;
                Failed?.Invoke();
                throw new IOException("Telegram session persistence failed.");
            }
            finally { CryptographicOperations.ZeroMemory(snapshot); }
        }
    }
    public override void SetLength(long value) { }
    public void StopSaving() { lock (this) _stopped = true; }
    protected override void Dispose(bool disposing)
    {
        lock (this) { _stopped = true; CryptographicOperations.ZeroMemory(_initial); base.Dispose(disposing); }
    }
}
