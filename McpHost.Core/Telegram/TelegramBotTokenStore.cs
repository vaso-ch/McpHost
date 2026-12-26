using System.Security.Cryptography;
using System.Text;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

/// <summary>Bot credentials are kept apart from the user session and MCP keys.</summary>
public sealed class TelegramBotTokenStore
{
    private readonly string _directory;
    private readonly ISecretProtector _protector;

    public TelegramBotTokenStore(string? directory = null, ISecretProtector? protector = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (directory is null && string.IsNullOrEmpty(local)) throw new IOException("Local application data unavailable.");
        _directory = Path.GetFullPath(directory ?? Path.Combine(local, "McpHost", "Telegram", "Bots"));
        if (_directory == Path.GetPathRoot(_directory)) throw new IOException("Invalid storage directory.");
        _protector = protector ?? new CurrentUserDpapiProtector();
    }

    public bool HasToken(string name)
    {
        var path = PathFor(name);
        StorePermissions.RejectLink(path);
        return File.Exists(path);
    }

    public IEnumerable<string> SavedSlots()
    {
        const string suffix = ".token.dpapi";
        if (!Directory.Exists(_directory)) yield break;
        StorePermissions.RejectLink(_directory);
        foreach (var path in Directory.EnumerateFiles(_directory, "*" + suffix))
        {
            var slot = Path.GetFileName(path)[..^suffix.Length];
            if (TelegramBotSettings.ValidSlot(slot) && HasToken(slot)) yield return slot;
        }
    }

    public bool SameBot(string slot, string token)
    {
        if (!ValidToken(token) || !HasToken(slot) || Load(slot) is not { } other) return false;
        return token.AsSpan(0, token.IndexOf(':')).SequenceEqual(other.AsSpan(0, other.IndexOf(':')));
    }

    public void Save(string name, string token)
    {
        if (!ValidToken(token)) throw new ArgumentException("Invalid bot token.", nameof(token));
        StorePermissions.PrepareDirectory(_directory);
        var plain = Encoding.UTF8.GetBytes(token);
        byte[] encrypted;
        try { encrypted = _protector.Protect(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var path = PathFor(name);
        var temporary = path + ".tmp";
        StorePermissions.RejectLink(path);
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
            File.Move(temporary, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public string? Load(string name)
    {
        var path = PathFor(name);
        StorePermissions.ProtectFile(path);
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 16_384) throw new IOException("Protected bot token exceeds limit.");
        var encrypted = new byte[(int)file.Length];
        file.ReadExactly(encrypted);
        var plain = _protector.Unprotect(encrypted);
        try
        {
            var token = Encoding.UTF8.GetString(plain);
            if (!ValidToken(token)) throw new CryptographicException("Invalid protected bot token.");
            return token;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(encrypted); }
    }

    public void Clear(string name)
    {
        var path = PathFor(name);
        StorePermissions.RejectLink(path);
        File.Delete(path);
    }

    private string PathFor(string name)
    {
        if (!TelegramBotSettings.ValidSlot(name)) throw new ArgumentException("Unknown bot slot.", nameof(name));
        return Path.Combine(_directory, name + ".token.dpapi");
    }

    private static bool ValidToken(string? token)
    {
        if (token is null || token.Length is < 30 or > 256) return false;
        var separator = token.IndexOf(':');
        return separator is > 0 and < 20 && token[..separator].All(char.IsAsciiDigit) &&
            token[(separator + 1)..].All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');
    }
}
