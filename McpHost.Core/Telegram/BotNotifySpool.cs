using System.Security.Cryptography;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

// Only a prevalidated codex notification can be recovered from the local spool.
public static class BotNotifySpool
{
    private sealed record Item(string KeyId, JsonElement Arguments, string? Slot = null);
    private static string Folder(SettingsService settings)
    {
        var root = Path.Combine(ToolStorageService.ResolveRoot(settings), "telegram-bot", "temporary", "spool");
        StorePermissions.PrepareDirectory(root);
        return root;
    }
    internal static bool Permitted(SettingsService settings, string keyId)
    {
        var s = settings.Current;
        return s.Configuration.Modules is { TelegramBot: true, WriteEnabled: true } &&
            s.Configuration.TelegramBot?.SlotForKey(keyId) != null &&
            s.Keys.Any(k => k.KeyId == keyId && k.Role == KeyRole.Client && !k.Revoked &&
                (k.ExpiresAt == null || k.ExpiresAt > DateTimeOffset.UtcNow) &&
                k.Scopes.Any(scope => scope.ModuleId == "telegram_bot" && scope.Operation == Operation.Write));
    }
    public static void Save(SettingsService settings, string keyId, JsonElement args)
    {
        if (!Permitted(settings, keyId) || !BotToolCatalog.Validate(BotToolCatalog.Notify, args) ||
            settings.Diagnostics.Sanitizer.ContainsKnownSecret(args)) return;
        var slot = settings.Current.Configuration.TelegramBot.SlotForKey(keyId);
        if (slot == null) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Item(keyId, args, slot));
        try
        {
            var protectedBytes = new CurrentUserDpapiProtector().Protect(bytes);
            TelegramWatchStore.Replace(Path.Combine(Folder(settings), Guid.NewGuid().ToString("N") + ".job"), protectedBytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static async Task DrainAsync(SettingsService settings, TelegramCommandRouter router, string slot, CancellationToken token)
    {
        foreach (var file in Directory.EnumerateFiles(Folder(settings), "*.job"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                StorePermissions.RejectLink(file);
                if (new FileInfo(file).Length > 1024 * 1024) continue;
                var bytes = new CurrentUserDpapiProtector().Unprotect(File.ReadAllBytes(file));
                try
                {
                    var item = JsonSerializer.Deserialize<Item>(bytes);
                    var policy = settings.Current.Configuration.TelegramBot;
                    if (item == null || policy?.SlotForKey(item.KeyId) != slot ||
                        (item.Slot ?? policy.TokenSlot) != slot || !Permitted(settings, item.KeyId) || item.Arguments.GetProperty("source").GetString() != "codex" ||
                        item.Arguments.GetProperty("kind").GetString() != "done") continue;
                    var result = await router.ExecuteAsync(BotToolCatalog.Notify, item.Arguments, token);
                    if (result.Data != null) File.Delete(file);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Keep the protected item for retry. */ }
        }
    }
}
