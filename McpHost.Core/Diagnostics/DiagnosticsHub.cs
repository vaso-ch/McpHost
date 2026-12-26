using System.Text.Json;
using System.Text.Json.Serialization;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Diagnostics;

public enum DiagnosticCode { HostStarted, HostStopped, StartupFailure, SettingsFailure, AuthFailure, ModuleFailure, HttpFailure, SdkFailure, ShimFailure, RunnerFailure, AuditUnavailable, TrafficUnavailable, SessionLimit }
public enum AuditOutcome { Success, Error, Cancelled, Timeout }
public sealed record AuditRecord(DateTimeOffset UtcTime, string CorrelationId, string? OperationId, string ClientId,
    string Module, string Tool, AuditOutcome Outcome, double DurationMs, string? SafeCode);
public interface IAuditSink { bool Write(AuditRecord record); }
public sealed class FileAuditSink(ProtectedJsonl file, SecretSanitizer sanitizer) : IAuditSink
{
    public bool Write(AuditRecord record) => file.Append(record with
    {
        UtcTime = record.UtcTime.ToUniversalTime(), CorrelationId = Guid.TryParse(record.CorrelationId, out _) ? record.CorrelationId : "unknown",
        OperationId = record.OperationId is null ? null : Guid.TryParse(record.OperationId, out _) ? record.OperationId : "unknown",
        ClientId = sanitizer.Id(record.ClientId), Module = sanitizer.Id(record.Module), Tool = sanitizer.Id(record.Tool),
        Outcome = Enum.IsDefined(record.Outcome) ? record.Outcome : AuditOutcome.Error,
        DurationMs = double.IsFinite(record.DurationMs) ? Math.Max(0, record.DurationMs) : 0,
        SafeCode = CallMetrics.SafeCode(record.SafeCode)
    });
}
public sealed class AuthFailureLimiter(int maximum = 5, TimeSpan? window = null, TimeProvider? time = null)
{
    private readonly object _sync = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(1);
    private long _start = (time ?? TimeProvider.System).GetTimestamp();
    private int _count;
    public bool TryAcquire()
    {
        lock (_sync)
        {
            if (_time.GetElapsedTime(_start) >= _window) { _start = _time.GetTimestamp(); _count = 0; }
            if (_count >= maximum) return false;
            _count++; return true;
        }
    }
}
public sealed class CallMetrics
{
    private readonly object _sync = new();
    private long _calls;
    private double _duration;
    private readonly long[] _buckets = new long[5];
    private readonly Dictionary<string, long> _failures = new(StringComparer.Ordinal);
    public static string? SafeCode(string? code) => code is null ? null :
        Enum.GetNames<ToolErrorCode>().Contains(code, StringComparer.Ordinal) || Enum.GetNames<ProtocolErrorCode>().Contains(code, StringComparer.Ordinal) ? code : "UNKNOWN";
    public void Record(ExecutionResult result, double milliseconds)
    {
        lock (_sync)
        {
            _calls++; _duration += Math.Max(0, milliseconds);
            _buckets[milliseconds <= 10 ? 0 : milliseconds <= 100 ? 1 : milliseconds <= 1000 ? 2 : milliseconds <= 10000 ? 3 : 4]++;
            if (result.IsError)
            {
                var code = SafeCode(result.Error?.Code.ToString() ?? result.ProtocolError?.Code.ToString()) ?? "UNKNOWN";
                _failures[code] = _failures.GetValueOrDefault(code) + 1;
            }
        }
    }
    public object Snapshot(int queueDepth, int activeCalls, DateTimeOffset? lastSuccess)
    {
        lock (_sync) return new
        {
            calls = _calls, failures = new Dictionary<string, long>(_failures), duration_count = _calls, duration_sum_ms = _duration,
            duration_buckets = new { le_10_ms = _buckets[0], from_10_to_100_ms = _buckets[1], from_100_to_1000_ms = _buckets[2], from_1000_to_10000_ms = _buckets[3], over_10000_ms = _buckets[4] },
            queue_depth = queueDepth, active_calls = activeCalls, last_success_at = lastSuccess
        };
    }
}
public sealed class DiagnosticsHub
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Converters = { new JsonStringEnumConverter() } };
    public SecretSanitizer Sanitizer { get; } = new();
    public ProtectedJsonl DiagnosticFiles { get; }
    public ProtectedJsonl AuditFiles { get; }
    public IAuditSink Audit { get; }
    public CallMetrics Metrics { get; } = new();
    public AuthFailureLimiter AuthFailures { get; } = new();
    private int _auditUnavailable;
    public bool AuditAvailable => Volatile.Read(ref _auditUnavailable) == 0;
    public DiagnosticsHub(string? settingsDirectory)
    {
        string? root = settingsDirectory;
        try
        {
            if (root is null || ProtectedJsonl.InsideRepository(root))
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                root = string.IsNullOrEmpty(local) ? null : Path.Combine(local, "McpHost");
            }
            if (root is not null && ProtectedJsonl.InsideRepository(root)) root = null;
        }
        catch (Exception) { root = null; }
        DiagnosticFiles = new(root is null ? null : Path.Combine(root, "diagnostics"), Sanitizer);
        AuditFiles = new(root is null ? null : Path.Combine(root, "audit"), Sanitizer);
        Audit = new FileAuditSink(AuditFiles, Sanitizer);
    }
    public void Log(DiagnosticCode code, Exception? exception = null, SettingsError? settingsError = null)
        => DiagnosticFiles.Append(new { utc_time = DateTimeOffset.UtcNow, code = Enum.IsDefined(code) ? code : DiagnosticCode.HttpFailure,
            exception = exception is null ? null : SecretSanitizer.ExceptionSummary(exception), settings_error = settingsError is { } error && Enum.IsDefined(error) ? error.ToString() : null });
    public void AuthenticationFailed() { if (AuthFailures.TryAcquire()) Log(DiagnosticCode.AuthFailure); }
    public void Record(AuditRecord record)
    {
        if (Audit.Write(record)) { Interlocked.Exchange(ref _auditUnavailable, 0); return; }
        if (Interlocked.Exchange(ref _auditUnavailable, 1) == 0)
            Stderr(Console.Error, "McpHost: audit storage unavailable. Phase 1 read operations remain available.", DiagnosticCode.AuditUnavailable);
    }
    public void Stderr(TextWriter writer, string fixedMessage, DiagnosticCode code = DiagnosticCode.ShimFailure)
    {
        Log(code);
        try { writer.WriteLine(Sanitizer.Text(fixedMessage)); } catch (Exception) { }
    }
    public bool Export(string destinationDirectory) => DiagnosticExport.Write([DiagnosticFiles, AuditFiles], destinationDirectory, Sanitizer);
}
