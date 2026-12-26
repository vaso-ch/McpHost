# ADR 0007: P1-G settings window and safe session metadata

- Status: implemented for P1-G
- Date: 2026-09-27
- Runtime: .NET 10 / SDK 10.0.401; existing MCP package versions unchanged

## Decision

McpHost.Tray now opens a WPF SettingsWindow from the main window and the tray Settings menu. Tray references McpHost.Core, not the Host executable. Core contains the UI-independent SettingsEditor, safe session contract and local operator client. No WPF or tray dependency was added to Core.

The settings window is usable while the host is stopped and before application keys exist. It does not start or stop the host. An absent application/client key leaves editing available and reports that listener startup is disabled.

The window has six sections:

1. Endpoint: fixed 127.0.0.1 and /mcp, editable validated port, listener eligibility and restart guidance.
2. Keys and scopes: separate application/client and local operator grids; masked import; generated client/shared/operator keys; application scope editing; staged revocation and zero-overlap rotation.
3. Policies: exact Origin allowlist and Demo flag. Telegram user/bot, Office, Playwright and write flags are disabled controls with an implementation notice. Saving through the window leaves only the Demo flag available and clears unavailable module flags.
4. Runtime limits: deadline, parallelism, queue capacity, default/maximum page size and message-byte limit.
5. Protection and audit: existing DPAPI CurrentUser toggle, storage/protection explanation, and a clear statement that audit configuration is not modeled/implemented yet.
6. Sessions: safe MCP metadata with explicit refresh; Telegram not_installed placeholders, disabled api_id/api_hash/bot-token fields, and disabled login/logout buttons explaining phase 2. Placeholder values are not stored.

Saving configuration is never presented as a successful Telegram or other integration connection. There are no new integration SDKs, credential schemas, environment/CLI secret sources or external secret stores.

## Editing and masking

SettingsEditor is a private edit buffer around SettingsService. Key changes remain staged until Save settings. Discard reloads saved settings. All candidates pass SettingsValidation and then SettingsService.SaveAndApply; validation/storage/protection errors use fixed safe text. A failed save leaves the effective service snapshot intact.

UI grids receive only KeySummary objects: key ID, client ID, role, scopes, safe state and a constant masked-secret string. They never receive ApiKey or SecretValue objects. Import uses PasswordBox and clears it after use and on window close. No reveal or clipboard action is provided. Generated secrets are usable by shared-settings clients such as the stdio shim; a separately configured client can import a known credential using the masked field. Operator keys are displayed in their own administration-only section and cannot receive application scopes or be offered as MCP client keys.

Managed PasswordBox/SecretValue strings have the same process-memory limitations documented in ADR 0002. There is no additional plaintext persistence, credential logging or ToString disclosure. Corrupt/undecryptable settings display a safe error and disable Save rather than silently replacing protected credentials.

## Save and live apply

The local settings store remains authoritative, including optional DPAPI CurrentUser. Saving first persists through SettingsService. The window then asks an already-running host to reload that same store, using the operator credential captured before the save. Capturing the old operator supports applying operator rotation/revocation without exposing its secret or turning it into an application key.

The minimal operator-only POST /admin/settings/reload route reads SettingsStore via SettingsService.Reload and refreshes ModuleRegistry lifecycle after a successful reload. It accepts no configuration or secrets in the request body. It shares the existing Host, Origin, Bearer, body-size and management admission guards and refuses changes once host shutdown has begun. This route exists only to apply settings-window saves; it adds no Start/Stop UI.

Policies, scopes, origins, limits and keys apply to the running host through its normal Desired/Current snapshot transition. The response reports Success, Error, RestartRequired and NotificationFailed. A changed endpoint remains desired-only while the current listener retains its original port, and the window explicitly reports a restart requirement. Session/key notification failures produce a warning rather than a silent claim of complete application.

If the host is stopped, an operator key is absent, authentication fails, or reload is unavailable, the window reports that settings were saved locally and the running host was not confirmed updated. Settings will load on the next host start. Creating the first operator key while a host without one is already running cannot authorize an immediate reload; that host must restart separately. Reopening the window after a pending port change loads the desired port, so a host still on the old port may also require a separate restart. The UI does not scan ports or start a host to work around either case.

SettingsHostClient uses only the effective literal loopback endpoint and active operator keys from settings. Redirects, proxies and cookies are disabled. Requests and response reads have finite two-second bounds; response memory is capped at 256 KiB. Safe failure results do not include response bodies, exception details, keys or full settings.

## Safe sessions API

Core exposes ISessionDirectory.ListSessions(), returning immutable SessionSummary values with ClientId, KeyId, State and ConnectedAt. No MCP transport session ID, credential, token or session material exists in that contract. SessionSummary.ToString is deliberately fixed. Host SessionBindings implements the interface and keeps its existing private transport-ID dictionary private.

GET /admin/sessions exposes those summaries for the window's refresh action. Both new routes are operator-only and separate from MCP tools. JSON uses the ASP.NET camelCase representation of the safe DTOs (clientId, keyId, state, connectedAt); the in-process contract uses normal .NET property names. The window shows client, state and connected UTC time, not even the optional key ID.

The list reports active sessions and filters revoked/expired keys and cancelled sessions. Existing KeyRevoked handling still cancels the underlying sessions and active HTTP streams. After a saved revocation is applied, related entries disappear. The window refreshes after Save and also supplies a manual refresh button. An unavailable host is explicitly distinguished from a successful empty list. Connected time and active state are metadata; no inaccurate computed idle-expiry deadline is shown. SDK idle teardown continues to remove the underlying binding.

## Verification

Tray's new Core project reference required a local-cache restore and refreshed Tray/packages.lock.json. No package version changed.

Final commands from the repository root:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

- Build: PASS, 0 warnings, 0 errors.
- Full solution tests: PASS, 130 passed, 1 skipped, 0 failed; 131 total.
- Seven new settings-editor tests cover offline setup, staging, masking/serialization, operator/client scope separation, restart versus live settings, invalid-save retention, rotation/revocation, fixed diagnostics, unavailable placeholders and protection failure.
- A real in-process Kestrel test uses separate host and UI SettingsService instances over the same temporary store. It checks operator-only access, safe in-process/HTTP session lists, omission of transport IDs and credentials, live Demo initialization, persisted key revocation, session disappearance, request rejection and pending-port restart behavior.
- An offscreen STA WPF harness under ignored .build/p1g-ui-check rendered all six tabs using synthetic settings, checked layout bounds, exercised invalid Save input and confirmed PasswordBox masking. A cramped key column was corrected. The harness did not show a desktop window or edit real user settings. This is a layout/control smoke check, not a full interactive desktop acceptance pass.
- Existing Host/Registry/Gateway/Shim/SDK/management tests remain green. Process execution succeeded; no WDAC/Application Control blocker occurred and none was bypassed.
- The existing DPAPI CurrentUser test skipped because its direct Windows API probe is unavailable in this execution context. Real DPAPI round-trip verification remains an operator-profile check.

## Files and scope

Added Core SettingsEditor, SettingsHostClient and SessionDirectory; WPF SettingsWindow XAML/code-behind; SettingsEditorTests; and this ADR. Updated Tray's project reference/lock, App and MainWindow entry points, Host gateway routes and SessionBindings metadata projection.

No P1-H Start/Stop wiring, P1-I runner, Telegram login, Office, Playwright or later chunk was implemented. No commit or push was made.
