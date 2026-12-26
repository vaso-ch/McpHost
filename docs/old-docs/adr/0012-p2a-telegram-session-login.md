# ADR 0012: Telegram user login and DPAPI session foundation

Date: 2026-09-27. Status: accepted for P2-A.

## Context

[Phase-2 P2-A and DECISIONS](../PLAN-phase2.md) and [TZ §8.5](../TZ-McpHost.md) require local secure login, profile-bound session protection, restart restore and local logout. MCP callers must never provide phone numbers, OTPs or passwords. P2-B and later tools remain outside this change.

## Decision

- Pin WTelegramClient 4.4.9 in the .NET 10 Core project, with a small connection interface for network-free lifecycle tests.
- The tray owns one local session manager. Settings → Sessions → Open Telegram session and the tray's Telegram session entry open the same WPF window. This is a local authentication foundation; the host registry and HTTP/MCP Telegram modules remain unavailable until P2-C. Exiting the tray disconnects Telegram; closing the session window keeps an established connection alive. Host start/stop retains its Phase-1 behavior.
- Save `api_id`, `api_hash`, phone number and the opt-in startup restore preference in `%LOCALAPPDATA%/McpHost/Telegram/settings.dpapi`. It is a separate app-settings document, version 1, always encrypted with DPAPI CurrentUser, regardless of the MCP-key protection preference. No environment, CLI-secret or external-vault sources. The tray does not redirect this store through its host `--config-path` option.
- All credential fields use PasswordBox. Existing secrets are never read back into controls. Saving a complete replacement clears the previous local session; this action is explained in the window. OTP, 2FA and email verification requests use a modal PasswordBox dialog. Those responses stay in memory and are not saved in settings. Cancellation closes the prompt and disposes the attempt. Account creation is not supported.
- Supply a custom Stream to WTelegram. The library reads the initial session and writes complete replacement snapshots. Each write receives an additional DPAPI CurrentUser envelope before touching disk. `session.dpapi` and temporary encrypted writes inherit the restricted current-user ACL; the existing StorePermissions helper rejects links/junctions. Replace atomically after flushing ciphertext. There is no plaintext session file or session export.
- Hold an exclusive `session.lock` file for the full client lifetime, including disposal and deletion. This prevents two tray processes from sharing or deleting an active session. The local lifecycle semaphore serializes login/settings/logout only; it is not the future P2-B API gate.
- WTelegram catches session-write exceptions internally. The stream therefore latches persistence failure, and the status cannot report connected after that failure. The failure flag is checked after login and on status reads.
- Restore is opt-in and requires an existing session. Use `LoginUserIfNeeded(reloginOnFailedResume: false)` and verify the current user through `Users_GetUsers(InputUser.Self)` before reporting connected. Restore has no prompt provider. Revoked authorization returns needs_auth, disposes the connection, and removes session material. Unreadable DPAPI data returns needs_auth / Reconfigure. No automatic re-login or reconnect loop.
- Login has a three-minute bound; TCP connection setup observes its cancellation token. Limit invalid-code/password attempts to one and disable automatic reconnects and flood-wait retries. Cancelled workers are observed before releasing the store lease.
- Status contains only state and a fixed error enum: needs_auth, connecting, connected. It contains no phone, name, user ID, access hash, credentials or raw exception text. WTelegram's process-wide logger is explicitly disabled before client construction because its messages may include sensitive values. No library exceptions enter diagnostics or UI.
- Logout stops session writes, disconnects/disposes the client, deletes the session and any interrupted session staging file, then releases the lease. Application credentials remain for the next explicit login. It does not call Telegram Auth_LogOut: remote revocation is a separate action in Telegram's Devices settings.
- No update manager, background long-poll, dialogs/history/search, bot credentials, allowlists or Telegram MCP tools are added. Disable unsolicited updates on this authentication client.

## Validation and limits

The [P2-A validation record](../acceptance/evidence/2026-09-27-p2a.md) records 218 passing tests (17 P2-A), with no warnings or skipped tests. `TelegramTests` exercises synthetic OTP/2FA, restart restore without a prompt, revoked authorization, cancellation, exclusive ownership, deletion and late-write prevention, DPAPI failures, swallowed persistence errors, safe serialization, Windows ACLs and a real CurrentUser DPAPI round-trip. An offline real-library construction/disposal check verifies the supplied stream path. Existing Phase-1 tests remain part of the full run.

Automated tests make no Telegram network calls and contain no real credentials or session strings. A live operator login/OTP/2FA smoke remains a manual check; it was not performed with a real account. Managed strings used by WPF and WTelegram cannot be reliably zeroed; controls are cleared promptly and owned byte buffers are zeroed on disposal. Later P2-B/C work must establish the host-side ownership/IPC boundary before exposing Telegram operations.

## Library references

The official [custom session storage example](https://github.com/wiz0u/WTelegramClient/blob/master/EXAMPLES.md#store-session-data-to-database-or-elsewhere-instead-of-files) describes the supplied Stream contract. The [client source](https://github.com/wiz0u/WTelegramClient/blob/master/src/Client.cs) and [session source](https://github.com/wiz0u/WTelegramClient/blob/master/src/Session.cs) were checked for restore and persistence semantics.
