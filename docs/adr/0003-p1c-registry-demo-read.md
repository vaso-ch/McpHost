# ADR 0003: P1-C registry and local demo read

Date: 2026-09-27. Status: implemented; build/API tests verified, host-process checks blocked by Windows Application Control in this execution environment.

## Contracts and registration

Module contracts live in McpHost.Contracts/Modules/ModuleContracts.cs. Core implements ModuleRegistry and DemoReadModule in McpHost.Core/Modules. Core remains UI-independent. No packages were added.

The composition root supplies module instances and enable-flag selectors directly. Registration validates contract version 1, descriptors/schemas, duplicate module IDs, duplicate tool names, missing dependencies and dependency cycles before publishing any catalog. There is no DLL discovery or plugin loader.

IHostModule provides Initialize, Start, Stop, GetStatus, Execute and Dispose. Registry InitializeAsync/RefreshAsync initializes and starts enabled modules in dependency order; Stop stops them in reverse order. Status exposes disabled, starting, ready, degraded, needs_auth, stopping, stopped and faulted, plus safe reason, last successful call and queue/active counts. An enabled unavailable module keeps its catalog, but calls return MODULE_UNAVAILABLE. RefreshAsync polls already-started modules for recovery. A stopped registry admits no new work; create a new instance to start a new host lifetime.

## Demo tool

- Module ID: demo. Tool: demo.list_items, read only.
- Flag: ModuleFlags.Demo (JSON configuration.modules.demo), default false. The settings template keeps every external flag and WriteEnabled false.
- Required scope: module demo, operation Read, for either a shared application key or per-client key. Operator credentials do not grant application-tool access. WriteEnabled is not required; no write tools are executable in this phase.
- Input JSON Schema: object with optional positive integer limit and opaque string cursor; additional and duplicate properties are rejected. Values above the configured maximum page size are clamped. Invalid cursors/argument types give a protocol-style invalid-parameters result.
- Output JSON Schema: items (array of string id/title objects), next_cursor (string or null), complete (boolean). The full schemas are in the descriptor.

The dataset contains 237 fixed synthetic items, demo-0001 through demo-0237. Versioned Base64 cursors encode the next offset and are not authorization tokens. There is no network or filesystem I/O in the module. It yields and checks cancellation between items. Oversized pages are shortened with a cursor preserving the remaining items; an item that cannot fit produces RESPONSE_TOO_LARGE without truncated data.

## Identity, policy and safe results

Registry.Authenticate uses SettingsService and creates an opaque RegistryCallContext with a generated correlation ID. That context is bound to its registry instance. Calls carry untrusted JSON arguments separately. Modules receive a ModuleExecutionContext with the confirmed client ID, correlation ID, deadline, cancellation token, current policy revision, role and scopes; no secret is included. Tool arguments cannot replace these fields.

SettingsService now exposes Capture (immutable snapshot plus monotonic revision) and SettingsChanged. Only successful activation increments the revision. Registry policy gates synchronize on settings changes and again on list/call/dispatch. Revoked, expired, replaced or wrong-registry identities fail authentication; scopes are checked against the current key. A disabled module is immediately hidden and known-name calls return MODULE_DISABLED. Denied queued/running calls receive cancellation; explicit RefreshAsync completes lifecycle stop/start transitions. Module methods never run under the global scheduling lock.

ExecutionResult distinguishes business errors (IsError, safe code, retryable and optional retry_after_seconds) from numeric protocol-style errors (-32700 parse error, -32602 invalid parameters). Successful results contain data and correlation_id. The contract includes the TZ error codes plus RESPONSE_TOO_LARGE for the required explicit size failure. Exceptions, arguments and result data are excluded from diagnostic ToString output; exception text/stacks never appear in failure results. These are transport-neutral API results, not an MCP server implementation.

## Bounds and cancellation

RuntimeLimits supplies page size 50/max 100, response limit 1 MiB, ordinary deadline 30 seconds, 100 pending calls per module and global parallelism 8. MaxMessageBytes now has a 256-byte minimum so a safe error envelope can fit. Configuration validation rejects invalid limits before use.

The registry uses bounded per-module queues and global admission counters, with round-robin selection across queues. Queue overflow returns RATE_LIMITED. Timers cover time waiting in the queue as well as execution; an earlier caller deadline wins. Queued cancellation removes the work and reclaims capacity. Runtime policy changes affect subsequent admission and execution; the deadline captured on admission is never extended.

Cancellation/timeout can complete the caller's result before a module returns, but the module retains its active slot until it actually finishes. This prevents a module that ignores cancellation from spawning unlimited background work. Modules must cooperate with lifecycle cancellation; stop waits are bounded, and resources of still-running calls are disposed only after those calls finish. No rollback of external effects is implied; this phase has no external effects.

## Host and scope

Host loads settings as in P1-B. Missing application keys still exit 1 without a listener. Valid settings register the demo from trusted code, initialize the registry, print module/tool registration counts and exit without opening a socket. Registered-tool counts are not a declaration that disabled tools are available.

No HTTP MCP, sessions, sockets, stdio tool bridge, status endpoint, Telegram/Office/Playwright modules, tray controls or audit pipeline were added. No list_changed capability or notifications are claimed. AC-1.4/AC-1.5/AC-1.9 are established at registry API level only; queryable status supports AC-1.7. HTTP/shim acceptance belongs to later chunks.

## Verification

- Build: PASS, zero warnings/errors, using dotnet build McpHost.slnx --no-restore with the existing restored packages.
- Registry tests: 28 cases cover flags and persistence, rights/revocation, duplicate IDs/tools, dependencies, lifecycle/recovery, pagination, size guards, context spoofing, protocol/business errors, cooperative demo cancellation, injected-time deadlines, bounded queues, ignored cancellation, global parallelism and exception sanitization.
- API regression run (excluding the two existing host-process checks): 59 passed, 1 DPAPI skip, 0 failed. Existing SDK tests are included.
- Full-suite run before the last four added registry cases: 55 passed, 1 DPAPI skip, 2 host-process timeouts. A direct host launch then reported FileLoadException: Windows Application Control blocked McpHost.dll (0x800711C7). No policy bypass was attempted; the process tests remain unchanged and are not counted as passing. A full-suite PASS remains unverified in this environment.

The operator should run dotnet build McpHost.slnx and dotnet test in an environment where the host assembly is permitted to execute. The optional real DPAPI round trip still requires an available Windows CurrentUser protection context, as recorded in ADR 0002.
