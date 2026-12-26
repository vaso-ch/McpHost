# ADR 0014: Telegram user module and session ownership

Date: 2026-09-27. Status: accepted for P2-C.

## Context

[Phase-2 P2-C](../PLAN-phase2.md) adds read-only `get_me` and connection status to the host. P2-A gave the tray a local interactive login manager and an exclusive `session.lock`; P2-B gave each manager an API gate. The host needs a clear owner for MCP calls without moving credentials into tool arguments.

## Decision

- The host composition root owns one `TelegramSessionManager` and registers `TelegramUserModule` under the existing `TelegramUser` flag. The module uses that manager's P2-B gate for fresh `get_me` Telegram I/O. The lifecycle semaphore protects connection disposal and session changes; it does not replace the API gate.
- Module start attempts opt-in restore and remains Ready even if authentication is needed, so `telegram_user_get_connection_status` is usable. `get_me` returns an explicit error until connected. Both tools require a `telegram_user` read scope; disabled tools are hidden and a known disabled tool returns MODULE_DISABLED.
- `get_me` requests self from Telegram and projects only ID, username, first/last/display name, bot and premium flags. It never serializes the TL user object, phone, access hash or session details. Connection status returns only state, safe error code, gate queue depth, fixed last error code/message and last-success time. Telegram exceptions map to safe registry errors.
- The tray retains the only interactive login UI. The host and tray managers point at the same CurrentUser-protected store; the exclusive lock prevents simultaneous ownership. If the tray holds it, host restore reports a safe unavailable state, and get_me returns MODULE_UNAVAILABLE. An operator must release tray ownership before host restore. Disabling the host module disconnects and releases the lease without deleting the protected session. No tray-host IPC or MCP credential flow is introduced here.
- Host `/status` uses the registered module lifecycle and the host manager's safe connection state. Bot and bridge remain stubs.

## Validation and limits

Offline fake tests cover flag and scope behavior, needs_auth and connected status, safe identity output, rate-limit/timeout mapping and redaction, host status mapping, and lease release on disable. No live Telegram account or network was used. The single-manager boundary is local to one host process; a future tray/host handoff can be designed separately without relaxing the session lock.
