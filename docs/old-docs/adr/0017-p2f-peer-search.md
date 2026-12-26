# ADR 0017: Peer-scoped Telegram message search

Date: 2026-09-27. Status: accepted for P2-F.

## Decision

`telegram_user_search_messages` requires a public peer type and ID plus a nonempty trimmed query. The connection resolves the peer only from its successful dialog pages and calls `Messages_Search` with that `InputPeer`. WTelegram represents `inputMessagesFilterEmpty` as a null filter. The tool never performs global search, reads message history as a side effect, or marks messages read. Unknown peers and invalid or expired cursors return a fixed FORBIDDEN outcome.

Search uses the P2-B session API gate and the P2-E safe message projection. The result always includes `incomplete`: true only when Telegram's `Messages_MessagesSlice` or `Messages_ChannelMessages` has its `inexact` flag. A count larger than the current page length alone indicates ordinary pagination, so it does not set `incomplete`.

A separate connection-owned cursor stores the peer, normalized query, UTC date bounds, offset message ID, and a 15-minute expiry. At most 256 tokens are retained. Tokens are random GUIDs with no embedded query, peer data, or access hash. Reconnect discards them. Date bounds require explicit UTC zero offset, are passed to Telegram, and are checked again before a message is returned. Results are sorted newest to oldest and expose only ID, UTC date, text, and media metadata.

## Validation

Offline fakes cover argument rejection, authorization and scope, peer discovery, pagination and cursor binding, explicit incomplete true and false, and safe flood, timeout, and revocation outcomes. No live Telegram network call was made.
