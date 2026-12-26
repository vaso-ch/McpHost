# ADR 0010: P1-J diagnostics, audit and metrics

- Status: implemented for P1-J
- Date: 2026-09-27
- Runtime: .NET 10 / SDK 10.0.401; existing package versions unchanged

## Decision and boundaries

Core owns SecretSanitizer, DiagnosticsHub, protected rolling JSONL storage, IAuditSink/FileAuditSink, AuthFailureLimiter, CallMetrics and DiagnosticExport. Core has no WPF dependency. Diagnostic records describe fixed operational events; audit records describe tool-call outcomes. Neither channel accepts request/response history from the runner or persists read arguments/results.

ModuleRegistry wraps its ordinary execution path to record each returned outcome, including success, validation/protocol errors, policy rejection, queue limits, cancellation and timeout. Audit occurs after the client-visible registry result is known. Noncooperative module work may outlive a cancelled result; its audit record describes that result, not rollback or confirmed termination of an external action. This phase implements no external writes or write-intent journal.

Read operations remain available when audit storage fails. The first failed audit append in an outage emits a fixed sanitized warning through diagnostics/stderr and sets audit_available=false. A successful later append clears the condition. The status indicator describes the last audit attempt; it is not an independent disk-health probe. A failure to write diagnostics does not recursively log or throw into the tool path.

## Sanitizer contract

SecretSanitizer provides text, JSON and identifier projection, known-secret detection, and an exception-to-fixed-summary mapping. Known settings secrets are registered when valid settings are saved or loaded; the bounded set keeps up to 512 distinct current/recent values. It never publishes that set. Known values are replaced before diagnostic writes or runner display.

Additional defenses redact Authorization/Bearer forms, credential assignments such as api_id/api_hash/password/OTP/session material, sensitive JSON properties, synthetic markers and obvious long mixed-character/hex token spans. Fixed safe error codes and generated GUID correlation/operation IDs remain useful. Pattern detection is a defense in depth, not permission to log arbitrary strings: unknown user content cannot be reliably classified as secret by a regex.

The diagnostic API therefore records only a DiagnosticCode enum, UTC timestamp, optional SettingsError enum and a fixed exception category. Exception Message, StackTrace, inner exceptions, arbitrary type names, request state, headers, bodies and complete configurations are never formatted. The ASP.NET/SDK ILogger provider ignores category names, scopes and state and never invokes the supplied formatter. Warning/error emissions are bounded per logger. This permits useful fixed diagnostics while preventing raw framework/SDK logging from becoming a side channel.

Audit identifiers are taken from the authenticated context and trusted registered module/tool descriptors. Unknown requested tool names are recorded as unknown, never copied from the request. Identifier projection and pre-write JSON sanitization provide another boundary. Only safe ToolErrorCode/ProtocolErrorCode names, or UNKNOWN, enter failure counters and audit codes.

The runner's former text/JSON redactor was replaced by this shared sanitizer. It still displays sanitized JSON bodies in memory and never turns UI history into audit. HostProcess retains its fixed stderr classification but passes input through the shared sanitizer first. SecretValue/ApiKey/AppSettings redacted ToString and JSON-ignore behavior remain in place.

## Wiring

- SettingsStore owns a lazily initialized DiagnosticsHub; SettingsService exposes the same instance. Load/save failures log only the SettingsError, including invalid JSON, DPAPI and storage failures.
- ModuleRegistry records tool outcomes and logs lifecycle, execution and disposal exceptions through fixed summaries.
- McpGateway retains ClearProviders and installs SafeLoggerProvider. Authentication rejection, malformed HTTP/JSON, gateway exceptions and host start/stop use the hub.
- Host Program routes startup stderr through the sanitizer and fixed StartupFailure events.
- ShimApplication and StdioBridge route their fixed diagnostics through the same hub/sanitizer. Stdout remains MCP-only; no logger is attached to stdout.
- McpRunnerClient uses the shared display sanitizer and safe transport/error diagnostics. No request/response body is written to diagnostic files.
- HostProcess.SafeFailure uses the shared sanitizer before choosing a fixed user-facing failure message.
- Export reprojects and sanitizes records again before writing its artifact.

## Audit schema

Each tool outcome is one JSONL record with exactly these fields:

| Field | Meaning |
| --- | --- |
| utc_time | UTC timestamp of the returned outcome |
| correlation_id | Registry-generated correlation ID |
| operation_id | Null in Phase 1; no external write operation exists |
| client_id | Authenticated settings identity, or anonymous for an invalid context |
| module | Registered module ID, otherwise unknown |
| tool | Registered tool name, otherwise unknown |
| outcome | Success, Error, Cancelled or Timeout |
| duration_ms | Monotonic duration including queue wait, excluding the audit append |
| safe_code | ToolErrorCode or ProtocolErrorCode name, null on success |

There are no arguments, results, headers, keys, tokens, API credentials, session data, user message text, search queries or arbitrary exception details. Business outcomes, diagnostics and metrics are separate from normal MCP result delivery.

Authentication failures emit no presented key, key-derived hash, remote text or supplied identity. A global limiter admits at most five auth-failure diagnostics per monotonic one-minute window per hub. Its memory is fixed-size; attackers cannot create a map of labels by varying keys. Unauthenticated requests rejected before tool dispatch do not create tool-call audit records.

## Storage, ACL and retention

Default directories are:

- LocalAppData/McpHost/diagnostics
- LocalAppData/McpHost/audit

A custom settings root uses its diagnostics and audit children. Runtime log storage is refused inside a detected repository (McpHost.slnx or .git directory/file in an ancestor). When settings are inside a repository, the hub instead uses the normal LocalAppData/McpHost root; if that is also inside a repository or unavailable, file sinks are disabled and reads degrade safely. No logs are placed beside product binaries merely because that is the working directory.

Each channel has its own defaults of 10 MiB per file, at most ten JSONL files and fourteen-day retention. Appends sanitize/serialize before opening a file and reject records over 64 KiB. A bounded named mutex serializes rotation and appends across processes, with a 250 ms acquisition bound. New files have UTC/time and random names; existing files are only appended, while rotation/retention removes whole files.

Retention removes files whose creation or last-write time is over fourteen days old before each append. Checking creation time also bounds a low-volume file that never reaches the size limit. Retention is activity-driven, not a background scheduler: dormant files are purged on the next append and expired files are excluded from export. Excess existing files are pruned to the count limit. Read metrics and /status do not perform filesystem maintenance.

StorePermissions is reused for current-user-only directory/file ACLs and rejection of links/junctions in the path. New files inherit the restricted directory ACL; existing files are protected again before use. Unix user-only modes remain the fallback on other platforms. Directory/ACL/storage exceptions produce safe failure results without paths or raw exception text.

## Export

DiagnosticsHub.Export(destinationDirectory) is an explicit local helper, not an automatic upload or new HTTP/UI route. It writes a new protected diagnostics-export.jsonl artifact and refuses repository destinations or an existing artifact. Sources are limited to the two bounded log channels and their current retention window.

Every source line is parsed again. Export admits only known flat metadata fields, validates/reprojects their values, drops nested or unknown payload fields and normalizes exception text to a fixed summary. It then applies the shared sanitizer twice at the export boundary. Oversized/invalid source records are omitted; raw file bytes are never copied into the output. Export failure returns false; any partially written artifact contains only records already scrubbed. The tests inject a marker into a legacy record to verify that export does real re-scrubbing rather than trusting its source files.

## Metrics and status

HostLifecycle.Snapshot adds metrics and diagnostics objects. Existing host, port, liveness/readiness and modules fields retain their schema; HostStatus.Parse ignores the additive fields.

Metrics contain:

- calls and failures grouped only by safe error-code enum names;
- duration_count and duration_sum_ms;
- five disjoint duration buckets: up to 10 ms, 10–100 ms, 100–1000 ms, 1000–10000 ms and over 10000 ms;
- current queue_depth and active_calls from registry status;
- last_success_at from the latest available module success timestamp.

There are no client/tool/user-text labels, chat/message IDs, keys or session labels. Counters and histogram storage are bounded. Retries and connection-success timestamps are not invented: the current registry does not track retries or a separate connection timestamp. Existing independent module states and last-success fields remain available.

## Verification

Final commands executed from host PowerShell:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 199 passed, 1 skipped, 0 failed; 200 total.
- Ten new P1-J tests pass. They cover shared redaction and safe codes, exception mapping, defaults/rotation/retention including active-file age, export re-scrubbing, repository exclusion, concurrent JSONL appends, auth limiting/reset, settings/DPAPI failures, SDK formatter suppression, tool outcome audit, queue/cancel/timeout failures, unavailable-audit read degradation and metrics.
- A real in-process gateway test drives runner success and module exception, repeated rejected authentication, malformed JSON, /status with metrics, runner transport failure and shim diagnostics. It checks that HostStatus.Parse remains compatible and that shim stdout contains no diagnostics.
- AC-1.10 scanner: PASS, zero synthetic-marker matches in generated diagnostics, audit records, export artifacts and captured diagnostic text/stderr. The scanner also passes for docs and shipped templates/fixtures; intentional constants remain only under Tests. Raw read payloads are absent from audit.
- Windows ACL verification executed and passed. A dedicated attribute directly probes Windows ACL APIs and will skip this platform-specific test if those APIs are unavailable, independently of the product helper.
- The existing DPAPI CurrentUser probe is the single skip in this execution context. Real operator-profile DPAPI verification remains separate.
- Existing Registry, Gateway, Settings, Shim, HostManagement, HostControl and Runner suites remain green. No package restore/version change or WDAC bypass was needed.

## Files and scope

Added Core Diagnostics/SecretSanitizer.cs, ProtectedJsonl.cs and DiagnosticsHub.cs; Host SafeLoggerProvider.cs; DiagnosticsTests.cs and WindowsAclFactAttribute.cs; and this ADR.

Updated Core SettingsStore/SettingsService, ModuleRegistry, McpRunnerClient and HostProcess; Host Program, McpGateway and HostLifecycle; ShimApplication and StdioBridge.

P1-J only. No P1-K packaging or acceptance-protocol fill-in, Telegram product modules/login/writes, write-intent journal, Office, Playwright, external log shipping or runner raw-history persistence. No commit, push or /usage command was performed.
