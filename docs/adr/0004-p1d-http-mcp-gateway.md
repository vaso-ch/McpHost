# ADR 0004: P1-D HTTP MCP gateway

- Status: accepted for P1-D
- Date: 2026-09-27
- Profile: .NET 10, SDK 10.0.401, ModelContextProtocol.AspNetCore 2.2.0, MCP 2025-11-25

## Decision

The Host composition root loads SettingsService and constructs ModuleRegistry with the existing DemoReadModule registration. McpGateway builds an ASP.NET Core application and maps the SDK Streamable HTTP endpoint with MapMcp at /mcp. Core remains independent of HTTP and UI. Package versions are unchanged.

Settings validation and CanStartListener run before application construction. Invalid settings, absent application keys, and operator-only settings cannot open a listener. The CLI still accepts only --config-path <directory>; rejected arguments are never echoed. Configuration and secrets continue to come from the existing settings store and optional DPAPI protection.

Kestrel explicitly uses Listen(IPAddress.Loopback, configuredPort). An empty application builder excludes environment and JSON endpoint overrides. There is no wildcard, IPv6, LAN, alternate-port fallback, or redirect middleware. The default remains 127.0.0.1:17841. Port conflicts produce a fixed startup failure message and a nonzero exit.

## Request boundary

- Every HTTP request passes SettingsService.Authenticate with forAdministration:false. Missing, wrong, revoked, expired, or operator-only credentials cannot unlock tools. Bearer values are never stored in session bindings or logged.
- Host must be exactly 127.0.0.1 with the configured port. An omitted port means HTTP port 80 and is accepted only when configured accordingly.
- Missing Origin is allowed. A present Origin must match SecurityPolicy.AllowedOrigins ordinally. Multiple or unknown origins fail with 403. CORS is not enabled.
- The current RuntimeLimits.MaxMessageBytes bounds both Content-Length and chunked requests. The default and Kestrel upper bound are 1 MiB. Bounded memory buffering never spills bodies to disk. Oversized requests return 413 and close the connection; malformed JSON returns a safe 400. Error responses do not include request values or exception details.
- Gateway logging providers are cleared. Authentication failures return 401 without redirect or OAuth challenges. The gateway makes no outbound HTTP requests, so it cannot forward Bearer credentials to a redirect target.

## Stateful sessions and limits

HttpServerTransportOptions explicitly sets Stateful, IdleTimeout of 30 minutes, EnableLegacySse=false, and MaxIdleSessionCount=128. ProtocolVersion is pinned to 2025-11-25; unsupported protocol headers are rejected. No legacy /sse route is mapped. GET event streams on /mcp remain part of Streamable HTTP.

SessionBindings associates SDK session IDs with authenticated KeyId values and cancellation sources. A NameIdentifier claim also enables the SDK's own identity comparison. Each subsequent request reauthenticates and checks session ownership. PerSessionExecutionContext=false lets registry handlers authenticate the bearer presented on the current request, rather than reuse initialize credentials.

A reservation acquired before SDK allocation bounds initializing plus established sessions to 128; excess initialization returns 429. There are at most 128 concurrent HTTP requests with no waiting admission queue, plus a Kestrel limit of 256 connections. The existing registry supplies bounded module queues, execution parallelism, and deadlines. These limits intentionally reduce the SDK's default idle-session allowance of 10000.

KeyRevoked cancels matching session lifetimes and aborts active HTTP streams. Authentication is rechecked while registering a session to close the initialize/revocation race. SDK idle expiration and DELETE remove bindings when the session task ends. SDK session closure is separate from revocation cancellation so DELETE can return its normal response. Teardown suppresses callback diagnostics and is best-effort.

Console lifetime handles Ctrl+C. ApplicationStopping closes sessions before listener shutdown waits for active requests; the hosted lifetime disposes the registry. Application shutdown releases the listening socket. There is no HTTP stop endpoint.

## MCP adapter

The SDK handles initialization, framing, notifications and cancellation. Only tools are advertised, with listChanged=false. SDK 2.2.0 unconditionally adds a logging capability during server construction; a supported outgoing message filter removes that capability from its initialize response. No resources, prompts, completions, or list-change notifications are advertised.

Tools/list uses ModuleRegistry.ListTools with a freshly authenticated context. Tools/call uses ExecuteAsync. Successful structuredContent is the registry payload, matching the advertised output schema; _meta.correlation_id carries the correlation ID. Business failures preserve the safe structured error envelope and isError=true. Registry protocol failures become McpProtocolException with a fixed message and the original numeric protocol code. Demo=false hides the tool and blocks direct invocation with MODULE_DISABLED.

SDK behavior was checked against the tagged [HTTP transport options](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.2.0/src/ModelContextProtocol.AspNetCore/HttpServerTransportOptions.cs), [Streamable HTTP handler](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.2.0/src/ModelContextProtocol.AspNetCore/StreamableHttpHandler.cs), and [server implementation](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.2.0/src/ModelContextProtocol.Core/Server/McpServerImpl.cs). The experimental session-run hook and deprecated Stateful options have narrowly scoped warning suppressions explaining the pinned profile.

## Verification

Executed from the repository root using host PowerShell and the existing package cache:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 78 passed, 1 skipped, 0 failed; 79 total.
- New gateway coverage: 17 passing cases, using real in-process Kestrel on temporary loopback ports and temporary settings directories with generated synthetic keys.
- Coverage includes actual server/socket addresses; initialization and tools-only capabilities; missing/wrong/operator Bearer; Host and ordinal Origin checks; demo list/call and disabled policy; session ownership; revocation and open-stream termination; malformed, oversized and chunked bodies; protocol errors and future-version rejection; DELETE; HTTP cancellation; occupied ports; no-key startup; session capacity; shutdown releasing the socket; and absence of legacy SSE.
- Both host-process smoke tests passed in this run. Earlier P1-C Application Control/process-launch blockers did not recur; no Application Control bypass was used.
- The existing DPAPI CurrentUser test skipped because its direct Windows API probe is unavailable in this execution context. Operator-profile DPAPI verification remains separate.
- The obsolete no-listener smoke assertion was replaced with corrupt-settings rejection; gateway tests now verify actual listener startup and shutdown. The 30-minute idle policy is configured explicitly, without a 30-minute wall-clock test.

## Scope

DemoReadModule remains the only product tool. No Telegram, Office, Playwright, shim wiring, tray controls, /status, /admin/stop, OAuth, or P1-E through P1-K work is included. No commit or push was made.
