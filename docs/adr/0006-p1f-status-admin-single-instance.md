# ADR 0006: P1-F status, administration and single instance

- Status: accepted for P1-F
- Date: 2026-09-27
- Runtime: .NET 10; SDK 10.0.401; ModelContextProtocol.AspNetCore 2.2.0 unchanged

## Decision and scope

The Host adds GET /status and POST /admin/stop as separate ASP.NET Core routes. They are outside MapMcp and never appear as MCP tools. This supersedes ADR 0004's statement that there is no HTTP stop endpoint and replaces its immediate session cancellation during shutdown with a bounded drain. Existing MCP transport, framing, session identity, revocation and body limits remain in place.

HostLifecycle owns host state, timestamps, admission accounting and the shutdown deadline. The composition root owns a per-configuration named mutex throughout Build/Run/disposal. Core remains UI-independent; its only supporting changes expose the settings store's resolved directory and allow registry disposal to share the host's remaining cancellation budget.

No tray controls, settings window, Telegram/Office/Playwright implementation, runner or P1-G through P1-K work is included.

## Authentication matrix

| Route | Application/shared/client key | Operator key | Missing, wrong, expired or revoked key |
| --- | --- | --- | --- |
| /mcp | Accepted with existing scopes | 401 | 401 |
| GET /status | Accepted | Accepted | 401 |
| POST /admin/stop | 401 | Accepted | 401 |
| Unknown ordinary paths | Authenticated before routing | Not an application credential | 401 |
| Unknown /admin paths | 401 | Authenticated before routing | 401 |

Status always performs both existing SettingsService.Authenticate loops, then selects an application or operator match. This avoids short-circuiting the second loop based on role. Other surfaces use their required role directly. Keys still come only from application settings, including optional DPAPI CurrentUser protection.

All routes enforce the existing literal 127.0.0.1 Host and configured port, ordinal Origin allowlist, and bounded request bodies. Missing Origin is allowed. There are no redirects or CORS changes. Management routes ignore MCP session/version headers and do not parse their bodies as MCP JSON. Stop accepts an empty body or ignores a bounded body. Oversized bodies return 413. A valid operator using the wrong HTTP method on /admin/stop receives 405.

Path classification handles routing's case-insensitive and trailing-slash forms so those variants cannot bypass the operator rule. MCP retains its 128-request admission limit. Management and other ordinary routes have a separate 16-request gate, keeping status/admin out of the MCP admission queue.

## Status schema

The response consistently uses snake_case. It contains no settings directory, credential, client identity, exception message or raw configuration. An example with Demo disabled:

~~~json
{
  "host": {
    "state": "ready",
    "version": "1.0.0.0",
    "started_at": "2026-09-27T12:00:00Z",
    "uptime_seconds": 10.5,
    "pid": 1234,
    "endpoint": "http://127.0.0.1:17841/mcp",
    "config_revision": 1,
    "last_check_at": "2026-09-27T12:00:10.5Z"
  },
  "liveness": true,
  "readiness": true,
  "port": { "configured": 17841, "listening": true, "state": "listening" },
  "modules": {
    "demo": { "enabled": false, "lifecycle": "disabled", "connection": "not_connected", "last_success_at": null, "error_code": null },
    "telegram_user": { "enabled": false, "lifecycle": "disabled", "connection": "not_connected", "last_success_at": null, "error_code": null },
    "telegram_bot": { "enabled": false, "lifecycle": "disabled", "connection": "not_connected", "last_success_at": null, "error_code": null },
    "bridge": { "enabled": false, "lifecycle": "not_installed", "connection": "not_connected", "last_success_at": null, "error_code": null }
  }
}
~~~

Liveness is true while serving the response. Readiness means registry initialization completed, the listener started and shutdown has not begun. Module availability is independent: a disabled or unavailable integration does not prevent the host serving status or MCP. The bridge entry describes the future integration, not the P1-E stdio process.

Host states are starting, ready, stopping, stopped and faulted. ApplicationStarted marks the listener ready; shutdown clears readiness immediately and clears the listening indicator when stopped. Uptime uses a monotonic clock. UTC started_at and last_check_at are supplied separately; config_revision comes from SettingsService.Capture(). The configured endpoint reflects effective settings, including the existing restart-required behavior for port changes.

Registry entries use ModuleRegistry.GetStatus(), including safe enum error codes and last_success_at. Telegram user/bot report disabled when their flags are off and not_installed if enabled without an implementation. Bridge reports not_installed. Snapshot generation makes no integration/network calls. Tests assert normal local status latency below one second.

## Graceful stop

An authorized stop sets stopping immediately, rejects new MCP admissions with 503, and returns 202 with {"status":"stopping"}. After that response completes, StopApplication signals the host lifetime. Repeated stop requests during the drain are accepted and do not reset its deadline. Status remains available during the drain with liveness=true and readiness=false.

IHostedLifecycleService.StoppingAsync runs the drain before hosted-service StopAsync closes Kestrel. Already admitted non-GET MCP requests may finish within one 15-second shutdown budget. Long-lived GET event streams do not hold the drain open. At completion or deadline, sessions are closed, remaining module calls are cancelled, and registry disposal shares the remaining budget. HostOptions.ShutdownTimeout is also 15 seconds, so later stages do not receive an additional independent wait budget. Ctrl+C and ordinary host lifetime shutdown use the same path.

ModuleRegistry.DisposeAsync(CancellationToken) prevents its existing stop/disposal waits from extending the host deadline. The no-argument IAsyncDisposable method remains available for existing callers. If a module ignores cancellation, registry waits end and its disposal is deferred until the actual call completes; the host does not claim an external operation was rolled back. Tests cover both cooperative cancellation and a synthetic module that ignores cancellation, and verify listener release within approximately 15 seconds.

## Per-configuration ownership and port failures

SettingsStore.DirectoryPath exposes the same resolved directory used to load settings. After successful load and CanStartListener, Program acquires ConfigurationInstance before building the listener. Its mutex name contains a SHA-256 hash of the normalized full directory path and current user identity. Windows paths are case-normalized and trailing separators removed; Windows identity uses the SID. The Local namespace provides Windows logon-session isolation in addition to the user-specific hash.

A dedicated background thread performs both WaitOne(0) and ReleaseMutex. This preserves mutex thread ownership across asynchronous host continuations. A second owner fails immediately. Abandoned ownership can be acquired after the prior process exits. Dispose releases ownership on the owning thread and joins it. This follows the [documented Mutex ownership rule](https://learn.microsoft.com/en-us/dotnet/api/system.threading.mutex?view=net-10.0).

The lock remains held through host shutdown/disposal and is released on startup failure too. No existing process is killed. Settings/authorization failure, single-instance conflict, instance-lock failure and port failure have fixed, distinct stderr diagnostics. Invalid CLI remains exit 2; these startup failures exit 1. Diagnostics do not echo CLI values, paths or settings secrets.

Kestrel still listens only on IPAddress.Loopback at the configured port. An occupied/unavailable port fails without selecting another port or stopping its owner. No packages, secret sources, MSIX requirement, or tray dependencies were added.

## Verification

Executed from the repository root using the existing package cache:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 123 passed, 1 skipped, 0 failed; 124 total.
- New P1-F tests: 21 passing cases. Existing P1-A through P1-E tests remain green.
- Status tests cover schema, liveness/readiness, safe independent module indicators, revision changes, no credential leakage, application/operator access, denied credentials, Host/Origin policy and sub-second response time without Telegram/Office.
- Route tests cover operator-only stop, missing/wrong/application key rejection, case/trailing-slash handling, wrong method 405, oversized bodies, revoked operator keys, and absence of status/admin from tools/list and tool execution.
- Shutdown tests cover prompt acknowledgement, idempotence, status during drain, rejecting new MCP work, completing admitted work, both cancellation behaviors at the 15-second deadline, and released sockets.
- Mutex tests cover normalized equivalent paths, distinct configurations, release/reacquisition, and real second-process rejection while the first remains alive. Process tests stop and restart the first host, and verify that an occupied-port owner remains untouched and the failed host releases its mutex.
- Process launches succeeded; no WDAC/Application Control blocker occurred and no bypass was used.
- The existing DPAPI CurrentUser test skipped because its direct Windows API probe is unavailable in this execution context; operator-profile verification remains separate.

No commits or pushes were made. No Telegram or P1-G+ work was started.
