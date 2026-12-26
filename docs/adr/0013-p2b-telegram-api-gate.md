# ADR 0013: Telegram API single-flight gate

Date: 2026-09-27. Status: accepted for P2-B.

## Context

[Phase-2 P2-B and DECISION 1](../PLAN-phase2.md) require one blocking gate for all Telegram API calls, with asynchronous waiters and safe status. [ADR 0012](0012-p2a-telegram-session-login.md) established a separate lifecycle semaphore for login, settings and logout; it is not an API gate.

## Decision

- The P2-A session manager owns one `TelegramApiGate` and exposes that same instance for subsequent user and bot API paths. Every Telegram API operation must use `ExecuteAsync`. The current WTelegram login/restore path runs through it, covering both library requests in that path. P2-C and P2-I must reuse this instance; creating a second gate for bot traffic would break the single-flight guarantee.
- A semaphore admits one operation at a time. Other callers wait with `WaitAsync`; queue depth counts waiting callers, excluding the active operation. Cancellation removes a waiter without invoking its operation.
- Operations return a typed result with either a value or a safe error enum. FLOOD_WAIT/RPC 420, timeout, revoked authorization and other failures map to fixed codes and messages. Raw Telegram exception text is never returned or stored in status. The last non-cancellation API error persists for local diagnostics. The session status includes gate queue depth and last error code/message; the local session window displays them.
- The login lifecycle keeps its existing three-minute bound and observes the worker before releasing the session lease. A bound expiry is reported as Timeout; explicit caller cancellation remains Cancelled. Gate failures leave the host running and login in needs_auth. No automatic retry is introduced.
- This is a reusable API primitive, not an updates consumer. No background long-poll, bot client, MCP Telegram tool or P2-C behavior is added.

## Validation and limits

Fake-only tests verify serial admission, visible queue depth, cancelled waiters, login using the shared gate, FLOOD_WAIT and timeout mapping, and absence of synthetic secrets in serialized status/results. No live Telegram network call was made. Later Telegram API paths must call the manager-owned gate, and P2-C will provide the MCP status surface.
