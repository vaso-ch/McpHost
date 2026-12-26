# ADR 0009: P1-I interactive MCP JSON runner

- Status: implemented for P1-I
- Date: 2026-09-27
- Runtime: .NET 10 / SDK 10.0.401; existing package versions unchanged

## Decision

The main window and tray menu now open one MCP Runner window owned by MainWindow. It offers an application/client profile selector, explicit Connect/Disconnect, a tool catalog, a JSON arguments editor, Execute/Cancel, a read-only formatted JSON response, correlation_id and elapsed time. Closing the runner clears its panes and session state, cancels its active request and closes only that window. It does not stop the host or exit the tray.

Core contains McpRunnerClient and immutable profile, tool and result records. It has no WPF dependency and never invokes ModuleRegistry. Every operation goes through the existing literal-loopback HTTP MCP endpoint and its ordinary authentication, session, scope, module and runtime policies. No gateway or module protocol behavior changed.

## HTTP and session lifecycle

Connect selects an active Client or SharedApplication key from settings and sends these POST requests to http://127.0.0.1:{port}/mcp:

1. initialize, with protocolVersion 2025-11-25, empty client capabilities and fixed runner clientInfo.
2. notifications/initialized, expecting HTTP 202.
3. tools/list, including bounded catalog pagination when nextCursor is present.

The initialize response must negotiate the supported protocol and supply an MCP session ID. The ID stays private in memory and accompanies subsequent requests in Mcp-Session-Id. Each request includes MCP-Protocol-Version and Accept: application/json, text/event-stream. Numeric JSON-RPC request IDs are generated locally and responses must match the request ID. The client accepts JSON or SSE data frames, ignores unrelated stream messages and rejects a stream without the matching response. For the existing gateway's finite POST response streams, it reads the bounded stream through completion before extracting the response.

Execute sends tools/call with the selected tool name and parsed editor object. Results display the JSON-RPC body with indentation, not raw HTTP headers. Both protocol errors and tool isError responses appear as errors while retaining their sanitized JSON body. correlation_id is extracted from nested metadata or structured errors when present, with a bounded single-line display value. Elapsed time uses Stopwatch.

The catalog is supplied by tools/list, including optional descriptions and input schemas. Tool selection starts arguments at an empty object; it does not invent credentials, optional cursor values or other schema values. An empty catalog explicitly reports that no tools are permitted by the current profile/module policy.

The client refreshes application settings before Connect/List/Call. The window also checks settings every two seconds. Metadata changes, key revocation/replacement, key expiry, or active-port changes invalidate the session, cancel its pending HTTP request and clear the catalog. Unchanged reloads preserve the session. HTTP 401/404, changed session headers, malformed protocol responses and interrupted transport also require explicit reconnect. There is no transparent re-initialize, retry or tool-call replay.

The port follows the P1-H active/configured pattern: use HostController.ActivePort while known, otherwise the persisted desired port. The runner creates no listener, starts no host and scans no ports. Redirects, proxies and cookies are disabled; native requests omit Origin and use the normal literal 127.0.0.1 Host header.

Disconnect drops local state immediately and attempts authenticated DELETE /mcp with a four-second bound when the session and key remain available. Dispose/window close drops the session without waiting for a cleanup request; existing server idle expiry handles abandoned sessions. No session ID is persisted.

## Keys, validation and display

Only non-revoked, unexpired Client/SharedApplication profiles are offered. Labels contain ClientId, role and a key-ID suffix. Operator profiles cannot initialize or execute MCP tools. Operator administration remains separate from the runner.

The selected key is revealed into Authorization: Bearer for each HTTP request and the header is cleared in finally. Keys are never inserted into the URL, clientInfo, JSON-RPC parameters, arguments, status text or saved UI state. Settings and optional DPAPI CurrentUser remain the only credential source. No environment, CLI, vault or external secret source was added.

Arguments are checked locally for valid JSON objects before HTTP. Errors show a line and byte position with fixed guidance and a highlighted editor border; parser exception text and argument contents are not copied into diagnostics. Core repeats the validation and refuses arguments/tool names containing known settings keys. A bounded display sanitizer removes known current/connection key values from decoded JSON strings and property names and redacts Authorization properties. This protection is confined to runner output; it is not a P1-J logging/audit scanner. Result/tool ToString methods do not dump raw bodies.

HTTP failures use fixed messages for rejected credentials, Host/Origin policy, missing sessions, message limits, host load, protocol errors and unavailable connections. No response error body or exception stack is copied into diagnostic text. Successful/tool-error JSON remains in the current response pane only. Nothing automatically writes requests, responses or raw history to disk or audit.

## Cancellation and bounds

Only one operation can run at a time. Execute is disabled while busy; Cancel is enabled while Connect/List/Call has an active cancellation source. Cancel interrupts HttpClient send/response reading through CancellationToken, drops the local session and reports a cancelled state. It explicitly does not promise rollback of an operation already admitted by the host. Reconnect is required before another call; no automatic retry is performed.

Arguments and responses are bounded to 1 MiB, and outgoing envelopes also honor the configured host message limit. Catalogs are bounded to 256 tools and 32 pages with repeated-cursor detection. Each operation has a finite deadline based on configured DeadlineSeconds plus four seconds for transport. Request headers, response streams and content objects are disposed after use. The window keeps only its current editors/catalog, and clears them on disconnect, invalidation or close.

## Verification

Executed from host PowerShell using the existing package cache:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 189 passed, 1 skipped, 0 failed; 190 total.
- 28 new runner cases pass. They cover JSON/SSE initialize-notification-list-call sequencing, session/protocol/Accept headers, Bearer-only credential injection and header clearing, profile separation, formatted JSON and correlation display, malformed/non-object arguments without HTTP, known-key argument rejection and display redaction, cancellation, safe HTTP/connection errors without retries, settings/key/port invalidation, unchanged reloads, DELETE cleanup, response IDs, session changes, malformed responses and size bounds.
- Real in-process Kestrel tests verify demo.list_items discovery, a limit=2 call returning two structured items, invalid tool parameters, disabled-demo hiding and direct-call policy denial, local revocation requiring re-initialize, and rejection of a wrong key. These tests exercise the normal gateway and registry policy boundary through HTTP.
- Existing SettingsEditor, Gateway, HostManagement, HostControl, Shim, Registry, Settings and SDK tests remain green.
- The existing DPAPI CurrentUser test skips because its direct Windows API probe is unavailable in this execution context. Operator-profile DPAPI verification remains separate.
- The WPF window compiles. An optional offscreen layout/control harness under ignored .build/p1i-ui-check also compiled, but Windows Application Control blocked launching its executable. It was not rerouted or retried through another executable. No WDAC bypass was attempted. Visual/offscreen and interactive desktop acceptance therefore remain unverified.
- No product package restore or version change was needed. Only the optional scratch harness required a restore from the local cache.

## Files and scope

Added:

- McpHost.Core/Runner/McpRunnerClient.cs
- McpHost.Tray/RunnerWindow.xaml and RunnerWindow.xaml.cs
- Tests/McpHost.Tests/McpRunnerTests.cs
- This ADR

Changed McpHost.Tray/App.xaml.cs and MainWindow.xaml / MainWindow.xaml.cs to expose the runner from the tray and main window.

P1-I only. No P1-J diagnostics deep dive, audit/history pipeline, Telegram login/SDK/modules, Office, Playwright, P1-K packaging or later feature. No commit, push or /usage command was performed.
