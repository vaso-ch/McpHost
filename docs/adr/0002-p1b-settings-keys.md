# ADR 0002: P1-B app settings, keys and policy snapshots

Date: 2026-09-27. Status: implemented; build and tests pass, with the real DPAPI round-trip test skipped where the Windows API is unavailable.

## Scope

P1-B supplies a UI-independent Core library and minimal host startup wiring. It introduces no HTTP listener, registry, tools, MCP sessions, shim authentication, Telegram integration or tray settings/Start/Stop UI. All existing projects remain on .NET 10 with SDK 10.0.401.

## Store and schema

The default directory is LocalAppData/McpHost, resolved through the Windows special-folder API. The host accepts only an optional --config-path <settings-directory>; this is a directory override for tests/local operation, not a secret input. Unknown/extra arguments, including API-key arguments, produce a fixed usage message without echoing their values.

SettingsStore reads/writes settings.json, version 1. A missing file produces defaults with no keys and all module/write flags disabled. Missing optional configuration properties retain defaults; omitted sections are not inherited from a prior snapshot. The version is required. Unsupported versions, unknown/duplicate JSON properties, null required structures, invalid enums, unsafe bind, invalid port/path, malformed origins/scopes and unbounded/invalid limits are rejected with fixed error codes. The document is capped at 1 MiB. See [the secret-free template](../settings.template.json); keys are intentionally empty and must be provisioned through local app settings APIs.

On Windows, the store directory has a protected DACL with FullControl for the current user and inheritance only to its own files/directories. Existing settings files receive an explicit current-user ACL before access; new files inherit the restricted directory ACL. Reparse points in the directory ancestry and store files are rejected. settings.lock contains no secrets and serializes store operations across processes; contention reports StorageUnavailable. The in-process settings service has its own lock for complete snapshot transitions. Non-Windows tests use owner-only directory permissions; DPAPI remains Windows-only.

The override must point to a dedicated application data directory: its ACL is deliberately restricted. Production secret-bearing settings must stay outside the repository. Test directories contain only synthetic markers and are removed after each test.

## Keys and secret handling

SecretValue generates 32 cryptographically random bytes (256 bits), encoded as Base64. Imported key values must contain 32–4096 printable non-whitespace ASCII characters; callers should use generated keys for entropy. Presented values are hashed to fixed-size SHA-256 buffers, then compared with CryptographicOperations.FixedTimeEquals. Temporary byte/hash buffers are cleared. Managed strings can remain in process memory; this is not protection against a compromised user process or memory dump.

Keys have separate key IDs and client IDs, never secret values as identity. Duplicate IDs/secrets and secret reuse as an identity are rejected. Roles:

- SharedApplication: shared-application identity, application scopes only. It cannot distinguish individual clients sharing that key.
- Operator: local-operator identity, host/admin scopes only; separate from application keys.
- Client: explicit client_id and module/read or module/write scopes; no admin scope.

Scopes default to empty (deny by default) for application/client keys. All external modules and write flags default to false. This chunk stores these policies; enforcement against actual tools belongs to the future registry/gateway. An operator key authenticates only when the caller explicitly requests administration; application keys cannot authenticate that way. CanStartListener requires a valid loaded snapshot and at least one unrevoked, unexpired application/client key. An operator key alone is insufficient.

SecretValue, ApiKey, AppSettings and result formatting redact secret material. Default JSON serialization excludes key collections/secrets; only the private persistence codec writes their actual values. Reveal is an explicit local provisioning API and must not be logged. Public store operations translate serialization, storage and cryptographic failures to fixed enum codes without raw or inner exceptions. No logging facility emits configuration or credentials.

No environment variable or vault supplies secrets. The only added package is System.Security.Cryptography.ProtectedData 10.0.0, already present in the operator's package cache. Existing MCP and test package versions are unchanged. The host never opens a socket: missing/invalid security exits 1; valid settings print a fixed skeleton message and exit 0; invalid CLI exits 2.

## DPAPI and persistence

Protection=None stores secrets only in the final ACL-protected settings.json. Protection=DpapiCurrentUser uses Windows DPAPI CurrentUser for the key payload; metadata/configuration remains in the versioned envelope. Undecryptable or corrupt protected payloads return DecryptionFailedReconfigure, with no plaintext fallback. Missing DPAPI support on save returns ProtectionUnavailable before touching the settings file. Reconfiguration through the future local settings UI is required when the Windows profile can no longer decrypt stored material.

With DPAPI, serialization/protection happens in memory, then only the encrypted envelope is written to a unique protected temporary file, flushed to disk and moved over the destination. The temporary file is removed on failure where filesystem access permits; it never contains plaintext keys. With DPAPI off, saving writes and flushes only the final settings file, without a plaintext temporary file or backup. This mode is deliberately not crash-atomic: interruption during write can leave an invalid file, which fails closed on next load. The prior in-memory effective snapshot remains on reported save failure. Use optional DPAPI when atomic replacement is needed. Secrets are never staged in a repository file.

## Reload, restart and revocation

SettingsService.SaveAndApply validates and persists first, then installs a complete immutable snapshot under a lock. Reload validates a full candidate before activation. Invalid load/reload/save keeps the previous effective snapshot; a fresh service with an invalid store cannot start a listener.

Desired holds persisted settings. Current holds effective settings with the original host endpoint until restart. A changed port sets RestartRequired and does not silently change Current.Host.Port; other valid policies apply atomically. Restarting the host/service instance loads the desired port as the effective endpoint. Later key changes preserve any pending port change.

Rotate persists a fresh key with the same identity/scopes and bounds the old key's remaining lifetime by an operator-selected overlap of 0–15 minutes (a P1-B definition of “short”). Zero overlap immediately revokes the old key. Authentication checks expiry on every call using an injectable TimeProvider. Revoke persists revocation before publishing state; after success, further authentication with that key fails, including after reload. Persistence failure reports failure and keeps the previous effective state.

KeyRevoked carries only key ID, and also fires on removal, secret replacement or identity/scope changes. Future session management subscribes here; no sessions exist in P1-B. Callbacks run after the snapshot is installed, outside the service lock. Callback failures set NotificationFailed without undoing revocation or exposing exception contents; the caller must handle that signal when sessions are added. Expiry always rejects authentication; there is no background session-expiry scheduler in this chunk.

## API entry points

- SettingsStore.Load/Save: versioned, ACL-protected persistence with safe SettingsResult errors.
- SettingsService.Reload/SaveAndApply: desired/effective policy snapshots and restart indication.
- SettingsService.GenerateKey/Authenticate/Rotate/Revoke: local key provisioning and authentication foundations.
- SettingsService.KeyRevoked: future session invalidation hook.
- SettingsValidation.Validate, SecretValue and CurrentUserDpapiProtector: validation and secret primitives.

These are trusted local settings APIs. The future gateway must authorize admin callers and enforce flags/scopes at execution time; exposing these methods as unrestricted MCP tools is not part of this design.

## Verification

Restore succeeded using the operator-populated local NuGet cache, including ProtectedData 10.0.0. Network package audit was not performed in this restricted environment. The normal shell helper was unavailable, so commands ran through a child process with build-tool directory variables set, as in P1-A; these variables are not product secret sources.

Commands used after the cache restore:

~~~powershell
dotnet build McpHost.slnx --no-restore
dotnet test McpHost.slnx --no-build --no-restore
~~~

Results: build PASS with zero warnings/errors; tests PASS, 33 passed, 1 skipped, 0 failed. The three existing P1-A SDK smoke tests remain green. Coverage includes defaults/partial overrides, Windows ACLs, key generation/comparison/roles, rotation expiry, persistent revocation and callback failures, invalid security/bind/reload, restart signaling, storage failure retention, encrypted-envelope persistence, decryption failure without fallback, and synthetic-marker diagnostics. Host process tests confirm missing keys fail even with synthetic environment values, CLI secrets are rejected without echo, and configured startup remains a no-listener stub.

The real DPAPI round-trip test probes ProtectedData directly and is explicitly skipped when that Windows API raises CryptographicException in the execution context. It was unavailable in this sandbox. Run the suite under the operator profile to verify the real CurrentUser round trip; do not count the injected-protector test as that verification. The failure-path tests run regardless of DPAPI availability.

This is the API-level foundation for AC-1.2, AC-1.10 and AC-1.12, supporting AC-1.5/AC-1.11. It does not claim the later HTTP, tool-policy or session acceptance criteria.
