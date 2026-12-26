using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Element;

public sealed record ElementCredentials(string Homeserver, string UserId, string DeviceId,
    string AccessToken, string? RefreshToken)
{
    public string Identity => Homeserver.TrimEnd('/') + "|" + UserId;
    public override string ToString() => "ElementCredentials [REDACTED]";
}

public sealed class ElementCredentialStore
{
    private readonly string _directory;
    private readonly ISecretProtector _protector;
    public ElementCredentialStore(string? directory = null, ISecretProtector? protector = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (directory is null && string.IsNullOrEmpty(local)) throw new IOException("Local application data unavailable.");
        _directory = Path.GetFullPath(directory ?? Path.Combine(local, "McpHost", "Element"));
        if (_directory == Path.GetPathRoot(_directory)) throw new IOException("Invalid storage directory.");
        _protector = protector ?? new CurrentUserDpapiProtector();
    }

    private string PathName => Path.Combine(_directory, "session.dpapi");
    public void Save(ElementCredentials credentials)
    {
        if (!ElementClient.ValidHomeserver(credentials.Homeserver) ||
            !credentials.UserId.StartsWith('@') || string.IsNullOrWhiteSpace(credentials.DeviceId) ||
            string.IsNullOrWhiteSpace(credentials.AccessToken))
            throw new ArgumentException("Invalid Element credentials.", nameof(credentials));
        StorePermissions.PrepareDirectory(_directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        byte[] encrypted;
        try { encrypted = _protector.Protect(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var temporary = PathName + ".tmp";
        StorePermissions.RejectLink(PathName);
        StorePermissions.RejectLink(temporary);
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                StorePermissions.ProtectFile(temporary);
                file.Write(encrypted);
                file.Flush(true);
            }
            File.Move(temporary, PathName, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
    public ElementCredentials? Load()
    {
        StorePermissions.ProtectFile(PathName);
        if (!File.Exists(PathName)) return null;
        using var file = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 65536) throw new IOException("Protected Element session exceeds limit.");
        var encrypted = new byte[(int)file.Length];
        file.ReadExactly(encrypted);
        var plain = _protector.Unprotect(encrypted);
        try
        {
            return JsonSerializer.Deserialize<ElementCredentials>(plain)
                ?? throw new CryptographicException("Invalid protected Element session.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(encrypted); }
    }
    public void Clear()
    {
        StorePermissions.RejectLink(PathName);
        File.Delete(PathName);
    }
}
