# ADR 0015: Telegram user dialog listing

Date: 2026-09-27. Status: accepted for P2-D.

## Context

[Phase-2 P2-D](../PLAN-phase2.md) adds `telegram_user_list_dialogs` after the P2-C read/status module. The public list must contain only safe peer identity and unread metadata. WTelegram pagination needs an offset peer, which may include an MTProto access hash.

## Decision

- The tool accepts an optional positive limit up to the configured host MaxPageSize, an optional opaque cursor, and `folder` = `main` or `archived` (Telegram folder IDs 0 and 1). Omitted folder means main. Unknown fields, folders and malformed cursors produce InvalidParams. The tool requires the existing `telegram_user` read scope.
- The connection calls `Messages_GetDialogs` under the session manager's existing P2-B API gate. It projects only `peer_id`, stable lowercase `peer_type`, title and the dialog's actual unread count. It does not return message previews, phone numbers, TL objects or access hashes. Folder header rows are not peers and are omitted.
- Pagination state is held inside the active connection for 15 minutes, capped at 256 cursors. The returned cursor is a random 128-bit token and contains no peer data or access hash. It binds to the selected folder. A reconnect, expired/unknown cursor, mismatched folder, unresolvable peer or Telegram peer-offset refusal produces a safe FORBIDDEN result. No partial list or raw exception text is returned in those cases.
- FLOOD_WAIT and timeout follow the existing gate mapping to RATE_LIMITED and TIMEOUT. Missing authentication returns AUTH_REQUIRED; unavailable protected storage returns MODULE_UNAVAILABLE. No history/message tool, preview or read marking is introduced.

## Validation and limits

Offline fakes cover disabled and scoped listing, pagination, main/archived folders, invalid arguments, foreign cursors, safe peer/rate/timeout errors, redaction and use of the shared gate. No live Telegram call was made. Cursors are intentionally valid only while the owning connection remains active; a caller restarts pagination after reconnect or expiry.
