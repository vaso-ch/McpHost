using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;

namespace McpHost.Core.Diagnostics;

public sealed record McpTrafficSummary(string Id, DateTimeOffset UtcTime, string ClientId,
    string Method, string Tool, int HttpStatus, string ResultSummary, long RequestBytes, long ResponseBytes);
public sealed record McpTrafficDetail(McpTrafficSummary Summary, string Request, string Response);
public sealed record McpTrafficPage(bool Available, McpTrafficSummary[] Items, int NextOffset);

// Payload files sit beside a small index in a UTC 30-minute bucket. Only metadata is read to fill the table.
public sealed class McpTrafficStore
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly string? _root;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public bool Available => _root is not null;

    public McpTrafficStore(string? settingsDirectory, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        if (settingsDirectory is null) return;
        try
        {
            var full = Path.GetFullPath(settingsDirectory);
            if (ProtectedJsonl.InsideRepository(full))
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) return;
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..12];
                _root = Path.Combine(local, "McpHost", "mcp-traffic-" + hash);
            }
            else _root = Path.Combine(full, "mcp-traffic");
            StorePermissions.PrepareDirectory(_root);
            Cleanup();
        }
        catch (Exception) { _root = null; }
    }

    public ResponseCaptureStream? BeginCapture(Stream response)
    {
        if (_root is null) return null;
        try
        {
            var path = Path.Combine(_root, "capture-" + Guid.NewGuid().ToString("N") + ".tmp");
            return new ResponseCaptureStream(response, path);
        }
        catch (Exception) { return null; }
    }

    public bool Append(string clientId, string method, string tool, string request, int httpStatus,
        ResponseCaptureStream capture)
    {
        if (_root is null) return false;
        lock (_gate)
        {
            try
            {
                capture.Finish();
                if (capture.Failed) return false;
                Cleanup();
                var now = _time.GetUtcNow();
                var bucket = Bucket(now);
                var directory = Path.Combine(_root, bucket);
                StorePermissions.PrepareDirectory(directory);
                var id = bucket + "-" + Guid.NewGuid().ToString("N");
                var requestPath = Path.Combine(directory, id + ".request.txt");
                var responsePath = Path.Combine(directory, id + ".response.txt");
                var bytes = Encoding.UTF8.GetBytes(request);
                File.WriteAllBytes(requestPath, bytes);
                StorePermissions.ProtectFile(requestPath);
                File.Move(capture.Path, responsePath);
                StorePermissions.ProtectFile(responsePath);
                var summary = new McpTrafficSummary(id, now, clientId, method, tool, httpStatus,
                    Summarize(responsePath, httpStatus), bytes.LongLength, new FileInfo(responsePath).Length);
                var indexPath = Path.Combine(directory, "index.jsonl");
                StorePermissions.RejectLink(indexPath);
                File.AppendAllText(indexPath, JsonSerializer.Serialize(summary, Json) + "\n", Encoding.UTF8);
                StorePermissions.ProtectFile(indexPath);
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    public McpTrafficPage List(int offset, int pageSize)
    {
        if (_root is null) return new(false, [], 0);
        if (offset < 0 || pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        lock (_gate)
        {
            Cleanup();
            var cutoff = _time.GetUtcNow().AddHours(-24);
            var items = new List<McpTrafficSummary>(pageSize + 1);
            var skipped = 0;
            foreach (var directory in Buckets().Reverse())
            {
                StorePermissions.RejectLink(directory);
                var index = Path.Combine(directory, "index.jsonl");
                if (!File.Exists(index)) continue;
                StorePermissions.RejectLink(index);
                // A bucket lasts only 30 minutes; this does not load payload files.
                foreach (var line in File.ReadLines(index).Reverse())
                {
                    McpTrafficSummary? entry;
                    try { entry = JsonSerializer.Deserialize<McpTrafficSummary>(line, Json); }
                    catch (JsonException) { continue; }
                    if (entry is null || entry.UtcTime < cutoff) continue;
                    if (skipped++ < offset) continue;
                    items.Add(entry);
                    if (items.Count > pageSize) return new(true, items.Take(pageSize).ToArray(), offset + pageSize);
                }
            }
            return new(true, items.ToArray(), -1);
        }
    }

    public McpTrafficDetail? Get(string id)
    {
        if (_root is null || id.Length != 45 || id[12] != '-' || !id[..12].All(char.IsAsciiDigit) ||
            !Guid.TryParseExact(id[13..], "N", out _)) return null;
        lock (_gate)
        {
            Cleanup();
            var directory = Path.Combine(_root, id[..12]);
            if (!Directory.Exists(directory)) return null;
            StorePermissions.RejectLink(directory);
            var index = Path.Combine(directory, "index.jsonl");
            if (!File.Exists(index)) return null;
            StorePermissions.RejectLink(index);
            McpTrafficSummary? entry = null;
            foreach (var line in File.ReadLines(index))
            {
                try
                {
                    var candidate = JsonSerializer.Deserialize<McpTrafficSummary>(line, Json);
                    if (candidate?.Id == id) { entry = candidate; break; }
                }
                catch (JsonException) { }
            }
            if (entry is null || entry.UtcTime < _time.GetUtcNow().AddHours(-24)) return null;
            var request = Path.Combine(directory, id + ".request.txt");
            var response = Path.Combine(directory, id + ".response.txt");
            if (!File.Exists(request) || !File.Exists(response)) return null;
            StorePermissions.RejectLink(request);
            StorePermissions.RejectLink(response);
            return new(entry, File.ReadAllText(request), File.ReadAllText(response));
        }
    }

    public void Cleanup()
    {
        if (_root is null) return;
        lock (_gate)
        {
            var cutoff = _time.GetUtcNow().AddHours(-24);
            foreach (var directory in Buckets())
            {
                StorePermissions.RejectLink(directory);
                if (!DateTimeOffset.TryParseExact(Path.GetFileName(directory), "yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var start)) continue;
                if (start.AddMinutes(30) <= cutoff) { Directory.Delete(directory, true); continue; }
                if (start >= cutoff) continue;
                var index = Path.Combine(directory, "index.jsonl");
                if (!File.Exists(index)) continue;
                StorePermissions.RejectLink(index);
                var retained = new List<string>();
                var expired = false;
                foreach (var line in File.ReadLines(index))
                {
                    McpTrafficSummary? item;
                    try { item = JsonSerializer.Deserialize<McpTrafficSummary>(line, Json); }
                    catch (JsonException) { continue; }
                    if (item is null) continue;
                    if (item.UtcTime >= cutoff) { retained.Add(line); continue; }
                    expired = true;
                    if (item.Id.StartsWith(Path.GetFileName(directory) + "-", StringComparison.Ordinal) &&
                        Guid.TryParseExact(item.Id[13..], "N", out _))
                    {
                        var request = Path.Combine(directory, item.Id + ".request.txt");
                        var response = Path.Combine(directory, item.Id + ".response.txt");
                        StorePermissions.RejectLink(request); StorePermissions.RejectLink(response);
                        File.Delete(request); File.Delete(response);
                    }
                }
                if (expired)
                {
                    var replacement = Path.Combine(directory, "index-replacement.tmp");
                    File.WriteAllLines(replacement, retained, Encoding.UTF8);
                    StorePermissions.ProtectFile(replacement);
                    File.Move(replacement, index, true);
                    StorePermissions.ProtectFile(index);
                }
            }
            foreach (var temp in Directory.EnumerateFiles(_root, "capture-*.tmp"))
                if (File.GetLastWriteTimeUtc(temp) < cutoff.UtcDateTime) File.Delete(temp);
        }
    }

    private IEnumerable<string> Buckets() => Directory.EnumerateDirectories(_root!, "????????????")
        .Where(path => Path.GetFileName(path).All(char.IsAsciiDigit)).OrderBy(path => path, StringComparer.Ordinal);
    private static string Bucket(DateTimeOffset time) => time.UtcDateTime.AddMinutes(-(time.Minute % 30))
        .ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);
    private static string Summarize(string path, int status)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = new byte[(int)Math.Min(file.Length, 65536)]; file.ReadExactly(bytes);
            var text = Encoding.UTF8.GetString(bytes);
            var json = text.StartsWith("event:", StringComparison.Ordinal) || text.StartsWith("data:", StringComparison.Ordinal)
                ? text.Split('\n').FirstOrDefault(line => line.StartsWith("data: ", StringComparison.Ordinal))?[6..] ?? "" : text;
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            if (root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message)) return Short(message.GetString());
            if (root.TryGetProperty("result", out var result))
            {
                if (result.TryGetProperty("structuredContent", out var structured) && structured.TryGetProperty("summary", out var summary))
                    return Short(summary.GetString());
                return "Result returned";
            }
        }
        catch (Exception) { }
        return "HTTP " + status;
    }
    private static string Short(string? text) => text is null ? "" : text.Length <= 180 ? text : text[..180];
}

public sealed class ResponseCaptureStream : Stream
{
    private readonly Stream _response;
    private readonly FileStream _copy;
    private bool _finished;
    public bool Failed { get; private set; }
    public string Path { get; }
    public ResponseCaptureStream(Stream response, string path)
    {
        _response = response; Path = path;
        _copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        StorePermissions.ProtectFile(path);
    }
    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        try { if (!Failed) _copy.Flush(true); }
        catch (IOException) { Failed = true; }
        finally { try { _copy.Dispose(); } catch (IOException) { Failed = true; } }
    }
    protected override void Dispose(bool disposing) { if (disposing) Finish(); base.Dispose(disposing); }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { _response.Flush(); try { if (!Failed) _copy.Flush(); } catch (IOException) { Failed = true; } }
    public override async Task FlushAsync(CancellationToken cancellationToken)
    { await _response.FlushAsync(cancellationToken); try { if (!Failed) await _copy.FlushAsync(cancellationToken); } catch (IOException) { Failed = true; } }
    public override void Write(byte[] buffer, int offset, int count)
    { _response.Write(buffer, offset, count); try { if (!Failed) _copy.Write(buffer, offset, count); } catch (IOException) { Failed = true; } }
    public override void Write(ReadOnlySpan<byte> buffer)
    { _response.Write(buffer); try { if (!Failed) _copy.Write(buffer); } catch (IOException) { Failed = true; } }
    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { await _response.WriteAsync(buffer.AsMemory(offset, count), cancellationToken); try { if (!Failed) await _copy.WriteAsync(buffer.AsMemory(offset, count), cancellationToken); } catch (IOException) { Failed = true; } }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { await _response.WriteAsync(buffer, cancellationToken); try { if (!Failed) await _copy.WriteAsync(buffer, cancellationToken); } catch (IOException) { Failed = true; } }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
