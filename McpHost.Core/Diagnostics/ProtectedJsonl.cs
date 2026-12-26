using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Diagnostics;

public sealed record LogStorageOptions(long MaximumBytes = 10 * 1024 * 1024, int MaximumFiles = 10, int RetentionDays = 14);

/// <summary>Bounded, current-user storage; every append is sanitized before opening the file.</summary>
public sealed class ProtectedJsonl
{
    private readonly SecretSanitizer _sanitizer;
    private readonly TimeProvider _time;
    public string? DirectoryPath { get; }
    public LogStorageOptions Options { get; }
    public ProtectedJsonl(string? directory, SecretSanitizer sanitizer, LogStorageOptions? options = null, TimeProvider? time = null)
    {
        DirectoryPath = directory is not null && !InsideRepository(directory) ? Path.GetFullPath(directory) : null;
        _sanitizer = sanitizer; _time = time ?? TimeProvider.System; Options = options ?? new();
        if (Options.MaximumBytes < 256 || Options.MaximumFiles is < 1 or > 10 || Options.RetentionDays is < 1 or > 14) throw new ArgumentOutOfRangeException(nameof(options));
    }
    public bool Append<T>(T record)
    {
        try
        {
            var clean = _sanitizer.Json(JsonSerializer.SerializeToElement(record, DiagnosticsHub.Json));
            var bytes = Encoding.UTF8.GetBytes(clean.GetRawText() + "\n");
            if (DirectoryPath is null || bytes.Length > Math.Min(Options.MaximumBytes, 65536)) return false;
            using var mutex = new Mutex(false, "McpHost-log-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DirectoryPath.ToUpperInvariant()))));
            bool held;
            try { held = mutex.WaitOne(TimeSpan.FromMilliseconds(250)); } catch (AbandonedMutexException) { held = true; }
            if (!held) return false;
            try
            {
                StorePermissions.PrepareDirectory(DirectoryPath);
                var files = Files().OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
                var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-Options.RetentionDays);
                foreach (var file in files.Where(f => f.LastWriteTimeUtc < cutoff || f.CreationTimeUtc < cutoff).ToArray()) { StorePermissions.RejectLink(file.FullName); file.Delete(); files.Remove(file); }
                foreach (var file in files) StorePermissions.ProtectFile(file.FullName);
                while (files.Count > Options.MaximumFiles) { files[0].Delete(); files.RemoveAt(0); }
                var active = files.LastOrDefault();
                if (active is null || active.Length + bytes.Length > Options.MaximumBytes)
                {
                    while (files.Count >= Options.MaximumFiles) { files[0].Delete(); files.RemoveAt(0); }
                    var name = _time.GetUtcNow().ToString("yyyyMMddHHmmssfffffff") + "-" + Guid.NewGuid().ToString("N") + ".jsonl";
                    active = new FileInfo(Path.Combine(DirectoryPath, name));
                }
                using var output = new FileStream(active.FullName, FileMode.Append, FileAccess.Write, FileShare.Read);
                output.Write(bytes); output.Flush(true);
                return true;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception) { return false; } // Never recursively log a storage failure or expose its path.
    }
    public FileInfo[] Files() => DirectoryPath is not null && Directory.Exists(DirectoryPath)
        ? new DirectoryInfo(DirectoryPath).GetFiles("*.jsonl") : [];
    public static bool InsideRepository(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "McpHost.slnx")) || (Directory.Exists(Path.Combine(current.FullName, ".git")) || File.Exists(Path.Combine(current.FullName, ".git")))) return true;
        return false;
    }
}

public static class DiagnosticExport
{
    // Only whitelisted metadata records are copied, even if a source file has been tampered with.
    private static readonly HashSet<string> Fields = ["utc_time", "correlation_id", "operation_id", "client_id", "module", "tool", "outcome", "duration_ms", "safe_code", "code", "exception", "settings_error"];
    private static Dictionary<string, object?> Project(JsonElement record, SecretSanitizer sanitizer)
    {
        var result = new Dictionary<string, object?>();
        foreach (var property in record.EnumerateObject().Where(p => Fields.Contains(p.Name)))
        {
            var value = property.Value;
            if (value.ValueKind == JsonValueKind.Null) { result[property.Name] = null; continue; }
            if (property.Name == "duration_ms")
            { if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var duration) && double.IsFinite(duration)) result[property.Name] = Math.Max(0, duration); continue; }
            if (value.ValueKind != JsonValueKind.String) continue; // Never export nested payloads disguised as metadata.
            var text = value.GetString()!;
            result[property.Name] = property.Name switch
            {
                "utc_time" => DateTimeOffset.TryParse(text, out var time) ? time.ToUniversalTime().ToString("O") : "unknown",
                "correlation_id" or "operation_id" => Guid.TryParse(text, out _) ? text : "unknown",
                "client_id" or "module" or "tool" => sanitizer.Id(text),
                "safe_code" => CallMetrics.SafeCode(text),
                "code" => Enum.TryParse<DiagnosticCode>(text, out var code) && Enum.IsDefined(code) ? code.ToString() : "unknown",
                "outcome" => Enum.TryParse<AuditOutcome>(text, out var outcome) && Enum.IsDefined(outcome) ? outcome.ToString() : "Error",
                "settings_error" => Enum.TryParse<SettingsError>(text, out var error) && Enum.IsDefined(error) ? error.ToString() : "unknown",
                "exception" => "Exception: operation failed.",
                _ => "unknown"
            };
        }
        return result;
    }
    public static bool Write(IEnumerable<ProtectedJsonl> sources, string destinationDirectory, SecretSanitizer sanitizer)
    {
        try
        {
            if (ProtectedJsonl.InsideRepository(destinationDirectory)) return false;
            StorePermissions.PrepareDirectory(destinationDirectory);
            var path = Path.Combine(destinationDirectory, "diagnostics-export.jsonl");
            StorePermissions.RejectLink(path);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            foreach (var source in sources)
            {
                if (source.DirectoryPath is null) continue;
                StorePermissions.PrepareDirectory(source.DirectoryPath);
                foreach (var file in source.Files().Where(f => f.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-source.Options.RetentionDays) && f.CreationTimeUtc >= DateTime.UtcNow.AddDays(-source.Options.RetentionDays)).OrderBy(f => f.Name, StringComparer.Ordinal).Take(source.Options.MaximumFiles))
                {
                    StorePermissions.RejectLink(file.FullName);
                    using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (input.Length > source.Options.MaximumBytes) continue;
                    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
                    foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.Length > 65536) continue;
                        try
                        {
                            using var document = JsonDocument.Parse(line);
                            if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                            var metadata = Project(document.RootElement, sanitizer);
                            var cleaned = sanitizer.Json(JsonSerializer.SerializeToElement(metadata));
                            // Repeat at the export boundary; neither raw files nor invalid records are copied.
                            cleaned = sanitizer.Json(cleaned);
                            var encoded = Encoding.UTF8.GetBytes(cleaned.GetRawText() + "\n");
                            output.Write(encoded);
                        }
                        catch (JsonException) { }
                    }
                }
            }
            output.Flush(true); return true;
        }
        catch (Exception) { return false; }
    }
}
