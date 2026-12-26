using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

// One private inbox and TLS identity per local client/agent pair, separate from the host outbox.
public sealed class TelegramAdapterInbox : IDisposable
{
    private sealed record Inbox(List<TelegramWatchEvent> Pending, HashSet<Guid> Accepted);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _agent;
    private readonly FileStream _lease;
    private readonly SemaphoreSlim _ready = new(0, 1);
    private Inbox _inbox;

    private static string DirectoryFor(string root, string client, string agent)
    {
        var name = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { client, agent })));
        var folder = Path.Combine(root, "telegram-adapters", name);
        StorePermissions.PrepareDirectory(folder);
        return folder;
    }

    public static X509Certificate2 Certificate(string root, string client, string agent, bool create,
        ISecretProtector? protector = null)
    {
        protector ??= new CurrentUserDpapiProtector();
        var path = Path.Combine(DirectoryFor(root, client, agent), "localhost.pfx.dpapi");
        StorePermissions.RejectLink(path);
        if (File.Exists(path))
        {
            var bytes = protector.Unprotect(File.ReadAllBytes(path));
            try
            {
                // Windows Schannel needs a user key container for server TLS. Do not persist it after disposal.
                var cert = X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
                if (!create || cert.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(1)) return cert;
                cert.Dispose();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (!create) throw new InvalidOperationException("Configure the built-in adapter in Tray.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
        var pfx = generated.Export(X509ContentType.Pfx);
        try { TelegramWatchStore.Replace(path, protector.Protect(pfx)); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        return Certificate(root, client, agent, false, protector);
    }

    public TelegramAdapterInbox(string root, string client, string agent)
    {
        _agent = agent;
        var folder = DirectoryFor(root, client, agent);
        var lease = Path.Combine(folder, "inbox.lock");
        StorePermissions.RejectLink(lease);
        _lease = new FileStream(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _path = Path.Combine(folder, "inbox.json");
        try
        {
            StorePermissions.RejectLink(_path);
            _inbox = File.Exists(_path)
                ? JsonSerializer.Deserialize<Inbox>(File.ReadAllBytes(_path)) ?? throw new InvalidDataException()
                : new([], []);
        }
        catch { _lease.Dispose(); throw; }
    }

    public bool Accept(TelegramWatchEvent data, string key)
    {
        if (data.Version != 1 || data.Kind != "telegram_user.new_message" || data.AgentId != _agent ||
            data.EventId == Guid.Empty || data.WatchId == Guid.Empty || key != data.EventId.ToString("D") ||
            data.PeerType is not ("user" or "chat" or "channel") || data.PeerId < 1 || data.MessageId < 1 ||
            data.MessageDate == default || data.MessageDate.Offset != TimeSpan.Zero) return false;
        lock (_gate)
        {
            if (_inbox.Accepted.Contains(data.EventId)) return true;
            Commit(new([.. _inbox.Pending, data], [.. _inbox.Accepted, data.EventId]));
            if (_ready.CurrentCount == 0) _ready.Release();
            return true;
        }
    }

    private void Commit(Inbox next)
    {
        TelegramWatchStore.Replace(_path, JsonSerializer.SerializeToUtf8Bytes(next));
        _inbox = next;
    }

    public async Task ForwardAsync(TextReader input, TextWriter output, CancellationToken token)
    {
        // A parent bot reads one event per stdout line. A lost acknowledgement replays the same event_id.
        while (!token.IsCancellationRequested)
        {
            TelegramWatchEvent? head;
            lock (_gate) head = _inbox.Pending.FirstOrDefault();
            var read = input.ReadLineAsync(token).AsTask();
            if (head is null)
            {
                // Exit when the parent closes stdin even if no event is queued.
                while (head is null)
                {
                    var ready = _ready.WaitAsync(token);
                    if (await Task.WhenAny(ready, read).ConfigureAwait(false) == read)
                    {
                        if (await read.ConfigureAwait(false) is null) return;
                        throw new InvalidDataException();
                    }
                    await ready.ConfigureAwait(false);
                    lock (_gate) head = _inbox.Pending.FirstOrDefault();
                }
            }
            await output.WriteLineAsync(JsonSerializer.Serialize(head, TelegramWatchEvent.Json)).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            var line = await read.ConfigureAwait(false);
            if (line is null) return;
            var ack = JsonSerializer.Deserialize<TelegramWatchAck>(line, TelegramWatchEvent.Json);
            if (ack is not { Accepted: true } || ack.EventId != head.EventId) throw new InvalidDataException();
            lock (_gate) Commit(_inbox with { Pending = _inbox.Pending.Skip(1).ToList() });
        }
    }

    public void Dispose() { _lease.Dispose(); _ready.Dispose(); }
}
