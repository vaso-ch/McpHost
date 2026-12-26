# ADR 0018: Telegram peer read allowlist

Date: 2026-09-27. Status: accepted for P2-G.

## Decision

The app settings document stores read and write peer allowlists as canonical `peerType` plus positive `peerId`. Duplicate entries are normalized by the settings editor; invalid entries and duplicates submitted directly to the store are rejected. Titles and Telegram access hashes are not authorization data and are never persisted in these entries. Peer IDs live in the ACL-restricted app settings JSON; DPAPI continues to protect the key payload only. No new secret store is added. The write list is modeled for later work; no write tool enforcement is added here.

The read default is **fail-closed**: an empty or missing list denies `list_dialogs`, `get_history`, `get_message`, and `search_messages` with FORBIDDEN before peer-scoped Telegram I/O. `get_me` and `get_connection_status` are independent of the chat allowlist. A nonempty list authorizes only exact peer type and ID matches. The module reads the latest effective settings snapshot on each call, so saved changes apply without rebuilding the host.

`list_dialogs` filters each fetched page to allowed peers. It continues through empty filtered pages, fetching at most 20 raw pages per MCP call. If that bound is reached, it returns the current opaque Telegram cursor; the client can continue. Each raw request goes through the existing Telegram session API gate. History, single-message, and search requests for denied peers fail before reaching the connection.

The Settings window exposes a Telegram user flag and peer checkboxes. It loads peer candidates directly from the operator's tray Telegram session, including up to 1,000 main and 1,000 archived dialogs per refresh, through its session gate. This operator view is independent of the MCP read allowlist so an empty list can be configured. Saved entries remain visible when the session is disconnected. Only peer type and ID are saved; titles are for display.

## Validation

Fake tests cover fail-closed behavior on all four peer tools, allowed and denied peers, dialog narrowing across empty pages, live settings changes, settings validation and protected roundtrip. This implements the AC-2.3 and §13 user-read narrowing policy. No live Telegram network call was made.
