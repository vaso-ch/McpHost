# ADR 0008: P1-H tray Start, Stop and status

- Status: implemented for P1-H
- Date: 2026-09-27
- Runtime: .NET 10 / SDK 10.0.401; existing package versions unchanged

## Decision

The WPF main window and NotifyIcon menu share one UI-independent HostController in Core. Both expose Start, Stop and Restart. The window shows host state, liveness, readiness, configured/listening port, PID, uptime and separate demo, telegram_user, telegram_bot and bridge states. A separate message area retains safe control diagnostics. Narrow windows scroll vertically.

Start is disabled while a command is pending, while starting/ready/stopping, or while this tray's child remains alive. Stop is available for a known running host, including an owned child still starting. Restart waits for successful Stop before attempting Start. A semaphore prevents overlapping commands and polls; Stop can cancel the readiness wait and then attempt the operator API while a child starts listening. No second listener is created inside the tray.

Main-window close cancels closing and hides it. Exit tray stops the DispatcherTimer, cancels local waits, detaches process tracking and exits the UI. It does not call the stop API or terminate a process. No production path uses Process.Kill. Host stderr/stdout are drained while attached, with bounded stderr classification; the process handle is released after exit. Closing pipes when the tray process itself exits does not request host shutdown.

## Host discovery and launch

HostProcessRunner searches these locations in order:

1. The tray executable/output directory.
2. Its host subdirectory (recommended for separate unpackaged publish outputs).
3. For the normal development layout Tray/bin/Debug-or-Release/net10.0-windows, the matching McpHost/bin/Debug-or-Release/net10.0 directory beneath the ancestor containing McpHost.slnx.

A candidate needs McpHost.dll and McpHost.runtimeconfig.json. McpHost.exe is preferred when present; otherwise dotnet launches the DLL. The full host output, including dependencies and runtime files, must be deployed together. There is no arbitrary disk search or automatic build/download. Missing output produces a fixed installation message. Execution-policy/launch errors produce a fixed message without exception details; no WDAC bypass is attempted.

ProcessStartInfo uses UseShellExecute=false and CreateNoWindow=true, so Start has no permanently open console. Arguments contain only the DLL path when needed and the settings directory when non-default. The tray accepts the same optional --config-path directory as the host and passes that directory to its child. Default settings use the existing LocalAppData store without an extra argument. Keys are never passed as command-line arguments or read from environment variables.

## Start, stop and failures

Start first checks authenticated GET /status. An existing responding host prevents another launch. Authentication failures, malformed responses and request timeouts are not proof that a host is stopped and do not trigger a launch. Connection failure permits Start, subject to valid settings and SettingsService.CanStartListener. Host's existing per-configuration mutex and fixed-port bind remain authoritative against startup races.

The controller loads persisted desired settings for each new process, then polls until readiness is true and the response PID matches its child. The readiness loop has a 15-second budget, plus at most one in-flight request. Early process exit ends the wait. The process remains tracked after a readiness timeout, which prevents duplicate Start and leaves explicit Stop available. No timeout kills a process or chooses another port.

Stop sends POST /admin/stop with an active operator key. An application key is never substituted. The controller waits up to 18 seconds, plus at most one in-flight request, for its child to exit or, for an external host, for the endpoint to become unreachable after stop acknowledgement. Restart is cancelled if shutdown cannot be confirmed. A foreign host that authenticates status can be stopped through its operator API; a foreign process is never killed.

Host stderr is mapped to fixed messages for configuration ownership, occupied/unavailable port, settings/key failure and lock failure. Unknown stderr produces a generic startup failure. Raw stderr, exception details, paths and keys never enter the message area. Endpoint/authentication, missing operator, missing executable and readiness/shutdown timeout failures have separate safe messages.

## Status transport and polling

HostControlClient is a sibling of SettingsHostClient. It consumes the existing P1-F snake_case schema without changing the host endpoints. Immutable records represent the host, port and module indicators. The parser validates basic schema and port consistency, admits only the four known module names, and projects module state strings through fixed vocabulary before display.

GET /status uses an active operator key when available, otherwise an active application/client key. POST /admin/stop uses only an active operator. Credentials come from current application settings, with existing optional DPAPI CurrentUser protection. Per-request Bearer headers are cleared after use. Redirects, proxies and cookies are disabled. The endpoint is always literal 127.0.0.1 at the selected configured port. Response reads are bounded to 256 KiB and requests to four seconds. A two-second limit initially timed out before Windows reported refused loopback connections; the real-process test verified the four-second bound distinguishes a stopped host correctly.

DispatcherTimer runs at two seconds while MainWindow.IsVisible and ten seconds while hidden. Commands and slow polls skip overlapping ticks. All UI updates run on the WPF dispatcher. Exit stops and detaches the timer. Polling never starts a replacement process. A tracked exit or failed status connection clears stale live status; module states are marked unavailable when there is no current response.

The controller remembers the active port while a host is known to be running. A saved port change is displayed separately and takes effect on Restart. SettingsWindow receives that active port for sessions/reload requests, so reopening settings during a pending port change still targets the running host in this tray session. After confirmed stop, settings are loaded afresh for the next start. A newly launched tray cannot discover an old port after settings were changed in an earlier tray session; it does not scan ports. The host mutex still prevents starting a second host for that configuration, with a visible failure.

Creating the first operator key while a host without one is already running does not grant that running host an unknown key. Its existing external shutdown/restart path remains necessary in that situation, as described in ADR 0007. Normal setup should save application and operator keys before Start.

## Verification

Executed from host PowerShell using the existing package cache:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 161 passed, 1 skipped, 0 failed; 162 total.
- 31 new P1-H cases cover snake_case parsing, independent stubs, fixed display vocabulary, application/operator status auth, operator-only stop, safe HTTP failures, response bounds, port consistency, lifecycle transitions, duplicate/concurrent Start, Stop during startup, existing-host detection, missing application key/executable, early exit diagnostics, readiness/shutdown timeouts, pending-port Restart, tracked exit, external-host Stop, polling intervals and executable discovery.
- A real-process test uses synthetic settings and a reserved loopback port. It launches the discovered host, waits for ready, restarts to a different PID, disposes the controller, verifies the host is still ready, and then stops it explicitly through the operator API.
- Existing SettingsEditor, HostManagement, Gateway, Registry, Shim and SDK suites remain green, including occupied-port/single-instance and graceful shutdown checks.
- The existing DPAPI CurrentUser test is skipped because the direct Windows API probe is unavailable in this execution context. Operator-profile DPAPI verification remains separate.
- An ignored offscreen WPF harness rendered the main window at normal and narrow widths and checked ready/stopped button states and all four module indicators. Visual inspection confirmed readable normal layout and vertical scrolling at narrow size. This is not a full interactive desktop/tray acceptance pass.
- No WDAC/Application Control bypass or new package was used. No MSIX requirement was added.

## Files and scope

Added Core HostControlClient/status records, HostController and HostProcessRunner/interfaces; HostControlTests; and this ADR. Updated Tray App, MainWindow XAML/code-behind and SettingsWindow code-behind; SettingsHostClient accepts the remembered active port for existing settings operations.

P1-H only. No P1-I MCP JSON runner, Telegram login/SDK, Office, Playwright or later phase. No commit, push or /usage command was performed.
