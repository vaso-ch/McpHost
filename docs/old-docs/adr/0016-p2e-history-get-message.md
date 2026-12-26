# ADR 0016: Telegram history and single-message reads

Date: 2026-09-27. Status: accepted for P2-E.

## Context

[Phase-2 P2-E](../PLAN-phase2.md) adds peer-scoped history and single-message reads after dialog listing. Telegram's history API returns newest messages first, while single-message lookup uses separate channel and non-channel methods. The public API must keep peer hashes and media bytes inside the connection.

## Decision

- Both tools accept a flat `peer_type` and positive `peer_id`. The connection resolves only peers learned from its own successful dialog pages. A caller lists dialogs first; a peer absent from that connection cache fails closed with FORBIDDEN. No caller-supplied access hash is accepted. An expired authorization or private/invalid peer returns a fixed safe error through the existing P2-B gate.
- `get_history` returns newest to oldest with a bounded limit. A random connection-owned cursor stores the offset message ID, peer, and date bounds for 15 minutes; at most 256 cursors are retained. Tokens contain no peer data or access hash. Reconnect, unknown/expired token, changed peer or changed bounds returns FORBIDDEN.
- `min_date` and `max_date` must be UTC ISO-8601 instants with an explicit zero offset. Bounds are applied after the Telegram page is fetched. Pages may contain fewer than the requested number of in-range messages, including an empty page with a continuation cursor when newer items are skipped. Reaching an item older than `min_date` ends pagination.
- `get_message` calls `Channels_GetMessages` for a cached channel and `Messages_GetMessages` for cached users/chats, then verifies the returned message belongs to the requested peer. The existing error vocabulary has no NOT_FOUND; missing and foreign messages both map to FORBIDDEN to avoid revealing cross-peer existence.
- Both tools return only message ID, UTC date, text, and optional media metadata (kind, filename, MIME type, size). No binary download, file reference, TL object dump, read-history method or mark-read call is used. Service messages have empty text and no media. Other media kinds expose only `kind=other`.

## Validation and limits

Offline fakes cover authorization and scope, strict arguments, descending pagination, cursor binding and expiry, UTC bounds, media metadata, found/not-found messages, rate limits, timeouts and secret redaction. No live Telegram call was made. The peer cache and cursors are intentionally lost when the connection ends. P2-F search and P2-G allowlist are outside this change.

The [WTelegram examples](https://github.com/wiz0u/WTelegramClient/blob/master/EXAMPLES.md#fetch-all-messages-history-from-a-chatuser) and [Telegram getHistory method](https://core.telegram.org/method/messages.getHistory) document descending history and offset pagination.
