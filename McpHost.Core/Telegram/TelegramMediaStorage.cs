using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

public sealed record TelegramMediaDownloadResult(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("peer_type")] string PeerType,
    [property: JsonPropertyName("peer_id")] long PeerId,
    [property: JsonPropertyName("message_id")] int MessageId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("mime_type")] string? MimeType,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);

internal sealed class TelegramMediaStorage
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private readonly string _directory;

    public TelegramMediaStorage(SettingsService settings, string clientId)
    {
        if (!ValidSegment(clientId)) throw new IOException("Invalid client storage directory.");
        var root = ToolStorageService.ResolveRoot(settings);
        StorePermissions.PrepareDirectory(root);
        var tool = System.IO.Path.Combine(root, "telegram_user_download_media");
        StorePermissions.PrepareDirectory(tool);
        var temporary = System.IO.Path.Combine(tool, "temporary");
        StorePermissions.PrepareDirectory(temporary);
        _directory = System.IO.Path.Combine(temporary, clientId);
        StorePermissions.PrepareDirectory(_directory);
    }

    public static void Cleanup(SettingsService settings)
    {
        try
        {
            var temporary = System.IO.Path.Combine(ToolStorageService.ResolveRoot(settings),
                "telegram_user_download_media", "temporary");
            if (!Directory.Exists(temporary)) return;
            for (var parent = new DirectoryInfo(temporary); parent is not null; parent = parent.Parent)
                StorePermissions.RejectLink(parent.FullName);
            foreach (var client in Directory.EnumerateDirectories(temporary))
            {
                if ((File.GetAttributes(client) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var file in Directory.EnumerateFiles(client))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    if (File.GetLastWriteTimeUtc(file) + Lifetime < DateTime.UtcNow)
                        File.Delete(file);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async Task<TelegramApiResult<TelegramMediaDownloadResult>> DownloadAsync(
        TelegramSessionManager session, TelegramDownloadMediaQuery query, bool overwrite, long maxBytes,
        CancellationToken cancellationToken, string? correlationId)
    {
        var temporary = "";
        try
        {
            var checkedMedia = await session.DownloadMediaAsync(query, null, maxBytes,
                cancellationToken, correlationId).ConfigureAwait(false);
            if (!checkedMedia.IsSuccess || checkedMedia.Value is null)
                return new(checkedMedia.Error, checkedMedia.Reason, checkedMedia.RetryAfterSeconds);
            var checkedTarget = Target(query, checkedMedia.Value);
            StorePermissions.RejectLink(checkedTarget);
            if (!overwrite && Reusable(checkedTarget, maxBytes))
                return new(await Result(query, checkedMedia.Value, checkedTarget, "already_present",
                    cancellationToken).ConfigureAwait(false));

            temporary = System.IO.Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
            TelegramApiResult<TelegramDownloadedMedia> downloaded;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                StorePermissions.ProtectFile(temporary);
                downloaded = await session.DownloadMediaAsync(query, stream, maxBytes,
                    cancellationToken, correlationId).ConfigureAwait(false);
                if (!downloaded.IsSuccess || downloaded.Value is null)
                    return new(downloaded.Error, downloaded.Reason, downloaded.RetryAfterSeconds);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (new FileInfo(temporary).Length > maxBytes)
                return new(TelegramApiError.MediaTooLarge);
            cancellationToken.ThrowIfCancellationRequested();
            var media = downloaded.Value;
            var target = Target(query, media);
            StorePermissions.RejectLink(target);
            var existing = File.Exists(target);
            var reusable = Reusable(target, maxBytes);
            if (reusable && !overwrite)
            {
                File.Delete(temporary);
                temporary = "";
            }
            else
            {
                File.Move(temporary, target, existing);
                temporary = "";
                StorePermissions.ProtectFile(target);
            }
            return new(await Result(query, media, target, reusable && !overwrite ? "already_present" : "downloaded",
                cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            if (temporary.Length != 0 && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private bool Reusable(string path, long maxBytes) => File.Exists(path) &&
        new FileInfo(path).Length <= maxBytes &&
        File.GetLastWriteTimeUtc(path) + Lifetime >= DateTime.UtcNow;

    private string Target(TelegramDownloadMediaQuery query, TelegramDownloadedMedia media)
    {
        var stem = $"{query.Peer.Type}-{query.Peer.Id}-{query.MessageId}" +
            (query.Thumbnail ? "-thumb" : "");
        return System.IO.Path.Combine(_directory, stem + "." + Extension(media, query.Thumbnail));
    }

    private static async Task<TelegramMediaDownloadResult> Result(TelegramDownloadMediaQuery query,
        TelegramDownloadedMedia media, string path, string status, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        await using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(reader, cancellationToken)
            .ConfigureAwait(false)).ToLowerInvariant();
        var expires = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).Add(Lifetime);
        return new(status, query.Peer.Type, query.Peer.Id, query.MessageId, media.Kind,
            CleanName(media.FileName, media.Kind, Extension(media, query.Thumbnail)), media.MimeType,
            info.Length, sha, path, expires);
    }

    private static bool ValidSegment(string text) => text.Length is > 0 and <= 64 && !text.EndsWith('.') &&
        Regex.IsMatch(text, "^[a-zA-Z0-9][a-zA-Z0-9._-]*$", RegexOptions.CultureInvariant) &&
        text is not "." and not ".." && !Reserved(text);

    private static bool Reserved(string text) => Regex.IsMatch(text.Split('.')[0],
        "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string CleanName(string? source, string kind, string extension)
    {
        if (string.IsNullOrEmpty(source)) return kind + "." + extension;
        var name = source.Replace('\\', '/').Split('/')[^1].Trim();
        name = new string(name.Where(c => !char.IsControl(c) && c is not ('<' or '>' or ':' or '"' or '|' or '?' or '*')).ToArray());
        if (name.Length == 0 || name is "." or ".." || Reserved(name)) return kind + "." + extension;
        return name.Length > 255 ? name[..255] : name;
    }

    private static string Extension(TelegramDownloadedMedia media, bool thumbnail)
    {
        if (thumbnail || media.Kind == "photo") return "jpg";
        return media.MimeType?.ToLowerInvariant() switch
        {
            "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
            "image/gif" => "gif", "video/mp4" => "mp4", "audio/mpeg" => "mp3",
            "audio/ogg" => "ogg", "application/pdf" => "pdf", "text/plain" => "txt",
            _ => "bin"
        };
    }
}
