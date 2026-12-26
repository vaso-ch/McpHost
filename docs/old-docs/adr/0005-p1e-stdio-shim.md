# ADR 0005: P1-E thin stdio shim

- Status: accepted for P1-E
- Date: 2026-09-27
- Profile: .NET 10, SDK 10.0.401, ModelContextProtocol 2.2.0, MCP 2025-11-25

## Decision

Replace the shim stub with a single-use StdioBridge backed by an explicit HttpClient. The shim forwards JSON-RPC messages between stdin/stdout and the already-running HTTP host. It does not implement tools, synthesize a second MCP client identity, or alter the host's initialize capabilities. ModelContextProtocol remains pinned at 2.2.0; HttpClientTransport/McpClient are deliberately not used because their connection and framing behavior would complicate the required no-reconnect policy.

The transport behavior follows the [MCP 2025-11-25 transport specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports): one JSON-RPC message per stdio line, a separate POST for each client message, JSON or SSE POST replies, an optional GET stream, session headers, and DELETE on teardown. This shim deliberately does not resume disconnected streams; the client must launch a fresh shim and initialize again.

## Configuration and credentials

The shim references McpHost.Core and loads the same SettingsStore/SettingsService as the host, including optional DPAPI CurrentUser protection. The default store remains %LocalAppData%\McpHost. Only --config-path <settings-directory> is accepted. Invalid CLI arguments are rejected without echoing them.

An active, unrevoked, unexpired SharedApplication key is required. A non-expiring active shared key is preferred over an expiring overlap key. Client and operator keys are not fallback credentials. Missing shared keys, corrupt settings, and invalid endpoints fail before producing stdout. Environment variables, stdin, query strings, and CLI arguments cannot provision a key.

The existing settings store uses an exclusive file lock even for reads. Simultaneous shim startup exposed that contention in process tests. The shim retries only StorageUnavailable from the initial local settings read: at most ten additional attempts, 50 ms apart. This does not retry HTTP traffic and does not weaken settings validation or change Core's store behavior.

The endpoint is constructed only from validated HostSettings. The bridge also explicitly asserts Bind=127.0.0.1, Path=/mcp, and port 1–65535. It constructs http://127.0.0.1:<port>/mcp; DNS names, localhost aliases, IPv6, custom schemes and alternate paths cannot be supplied. The shim never starts the host.

SocketsHttpHandler uses AllowAutoRedirect=false, UseProxy=false and UseCookies=false. Bearer is revealed only into each request's Authorization header. Request headers are cleared in finally blocks, and requests, responses, streams and HttpClient are disposed. No bearer is placed in DefaultRequestHeaders, URLs, diagnostics or JSON-RPC messages. SecretValue and ApiKey retain their existing redacted representations. Managed strings cannot be reliably zeroed; no additional secret store or unmanaged secret copy is introduced.

## Message and session handling

Each bridge owns one HttpClient and one upstream MCP session. The initial client initialize message is forwarded unchanged. Its response headers supply the session ID; its result supplies the negotiated protocol version. Only the existing 2025-11-25 profile is accepted. The initialize result, including capabilities and server information, passes through unchanged. Initialize errors pass through once and terminate the bridge.

Subsequent POSTs, the single GET stream, and DELETE carry Bearer, the session ID and the negotiated protocol header. POST accepts application/json and text/event-stream. Notifications and JSON-RPC responses are forwarded too. A 202 acknowledgement produces no stdout message. String and numeric request IDs retain their JSON semantics, including escaped strings. The shim does not invent protocol methods or automatically repeat calls.

POST and GET SSE parsing emits only JSON-RPC data payloads. Comments and event/id/retry framing are stripped; empty priming events are ignored; multiline data is combined and serialized to one compact UTF-8 JSON line. JSON responses are emitted as one line. Server-pushed requests and notifications reach stdout, and client replies return through POST. All stdout writes are serialized. Diagnostics contain fixed safe messages and go only to stderr.

Request POSTs can run concurrently. Cancellation notifications and replies use the input dispatch path without waiting behind active tool requests. This preserves cancellation when request capacity is full. The shim forwards upstream protocol/business errors without replacing their codes or payloads. HTTP authentication, policy, size, capacity, redirect, server and connection failures produce a safe diagnostic and a JSON-RPC error with the original request ID when known. Ambiguous disconnection/timeout errors explicitly say that the outcome may be unknown and no retry was attempted.

## Bounds and lifetime

- Stdin lines are bounded in bytes before UTF-8 decoding or JSON parsing. Malformed UTF-8/JSON and oversized messages terminate with an explicit protocol error and stderr diagnostic.
- RuntimeLimits.MaxMessageBytes bounds stdin, output, JSON response bodies, complete POST SSE bodies and individual GET SSE event blocks. The default is 1 MiB. The long-lived GET stream may carry multiple bounded events over time.
- At most min(16, RuntimeLimits.QueueCapacity) request POSTs are active. There is no unbounded waiting request queue. Excess requests receive an explicit error and terminate the bridge. Notifications/responses have one reserved dispatch path, and there is at most one GET stream. The output lock has only those bounded producers.
- Connection establishment is bounded to five seconds; POSTs use RuntimeLimits.DeadlineSeconds; GET response headers have a five-second deadline. A quiet established GET stream may remain open. There is no application-level HTTP retry, automatic stream reconnect, or replay of tools/call.
- EOF stops input, permits a two-second drain, cancels remaining work and the GET stream, and attempts one authenticated DELETE with a two-second deadline. Unfinished requests receive safe errors rather than claimed success. DELETE is best-effort, including after revocation.
- Clean EOF exits 0. Configuration, authentication, upstream and protocol failures exit nonzero. Fatal upstream failure terminates even while stdin remains open. Blocked stdout has a bounded write deadline.

## Verification

The new Core project reference required refreshing dependency lock files. Restore succeeded using only the existing local package cache; no package version was changed.

Final commands from the repository root:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 102 passed, 1 skipped, 0 failed; 103 total.
- P1-E coverage: 24 passing cases, with both actual shim subprocesses and in-process bridges against real IPv4 loopback Kestrel listeners.
- Real-host tests compare direct HTTP and shim demo results/capabilities, verify MCP-only stdout, separate sessions for two processes with overlapping IDs, revocation, independent client access, host-down failure, EOF DELETE and rejection of stale sessions.
- Controlled loopback servers verify no redirect target receives any request, JSON and POST/GET SSE framing, server request/reply forwarding, cancellation at full request capacity, original upstream errors, HTTP 401/403/413/429/500 handling, response limits, timeouts, excess-request rejection and absence of retries.
- Configuration tests cover missing shared keys, corrupt settings and rejected secret CLI arguments, with a synthetic environment key proving there is no environment fallback. All markers and keys are synthetic.
- Process launch and local-cache restore succeeded in this run. No WDAC/Application Control bypass was used or needed.
- The existing DPAPI CurrentUser test skipped because its direct Windows API probe is unavailable in this execution context. Run that verification under the operator profile.

## Scope

No Telegram, Office, Playwright, tray controls, /status, /admin/stop, single-instance handling, OAuth, legacy /sse route, JSON runner, or P1-F through P1-K implementation. No commit or push was made.
