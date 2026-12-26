# План фазы 2 — McpHost Telegram (user-read first)

Статус: план будущей реализации. Источник требований: [ТЗ](TZ-McpHost.md), прежде всего §8, §12.3 (AC-2.1–2.12), §13; [обзор документации](README.md); решения владельца ниже. При расхождениях приоритет у ТЗ, затем у раздела DECISIONS. Этот документ не подтверждает выполнение приёмки.

Обновление 2026-09-27: реализованы P2-A, P2-B, P2-C, P2-D, P2-E, P2-F и P2-G; P2-H и последующие блоки остаются планом. Полная приёмка фазы 2 не заявляется. **No push.** Не использовать Codex `/usage` reset. Office/Playwright вне тела этого плана (фазы 3–5).

## DECISIONS (owner 2026-09-27 via CoS)

Обязательные решения для фазы 2; они уточняют §8/§13 и обязательны для блоков ниже.

1. **Updates / Telegram gate.** McpHost **не** ведёт собственный фоновый long-poll Telegram. Держит **cache** загруженных данных. На каждый клиентский MCP-вызов `getUpdates` (или эквивалентный fetch): подтянуть новое из Telegram в cache и вернуть. Cache живёт **24h** с последнего доступа, иначе сбрасывается. **Один** blocking gate к Telegram API (mutex/queue) — параллельных TG-запросов нет; остальные вызовы ждут асинхронно в очереди.
2. **Session at rest (WTelegram).** Материал сессии защищается **DPAPI CurrentUser** (не env, не внешний vault).
3. **Порядок.** Сначала **user-read** (login + dialogs + history); bot send/status — **позже**, после DoD user-read.

Дополнительно (owner / §13):

- Отдельные bot tokens для Hermes и Grok — позже (не смешивать ownership одного token).
- Allowlist чатов на чтение и запись — в app settings (UI с галочками), enforcement в tools.
- Secrets только app settings + DPAPI; **не** env и **не** 1Password.

## 1. Цель и границы

Результат фазы 2 (в рамках этого плана): модуль Telegram user-read на WTelegramClient — login/OTP/2FA через secure local UI, DPAPI session store, single-flight gate к Telegram API, tools чтения (get_me, status, dialogs, history, message, search), per-chat read allowlist, on-demand updates cache для bot consumers; затем bot credentials/status/send по allowlist с idempotency.

В фазу входят: фундамент session/login (P2-A), gate (P2-B), user tools read/status (P2-C…F), allowlist UI (P2-G), updates cache path (P2-H), bot later (P2-I). Состояния модулей и ошибок Telegram отражаются в status без secrets.

Вне тела этого плана / вне текущих chunks: OfficeBridge, Excel/Outlook/VSTO, Playwright, Windows Service, multi-user, публичный webhook, secret chats, download_media, forward/edit/delete/mark_read, user send (AC-2.4–2.6) до отдельного chunk после user-read DoD, полная Hermes job queue и Grok routing (AC-2.9, AC-2.11) — после bot foundation. User send и Hermes/Grok фиксируются как последующие deliverables фазы 2, не блокируют старт P2-A…G.

## 2. Зафиксированные ограничения

- Только .NET 10 host/core/contracts/tray (как фаза 1). Библиотеки: WTelegramClient (user), Telegram.Bot (bot, с P2-I).
- Secrets и session material — только LocalAppData/McpHost + ACL + DPAPI CurrentUser для session at rest. Нет env, 1Password, CLI secrets, repo config с секретами.
- Login/OTP/2FA — **не** через аргументы MCP tools; только secure local UI/request (tray/console), см. §8.5.
- Один blocking gate ко всем вызовам Telegram API (user и bot); queue depth / last error (без secrets) видны в status.
- Нет фонового long-poll от host; updates — on-demand + cache TTL 24h (DECISION 1).
- Peer наружу: type + ID; MTProto `access_hash` только внутри host, клиенту не отдавать.
- Чтение не помечает сообщения прочитанными автоматически. Secret chats вне v1.
- Модули `telegram_user` / `telegram_bot` выключены по умолчанию (flags в settings); известное имя tool не обходит flags/scopes/allowlist.
- Bot и user credentials независимы; bot не выдаёт user-history (§8.1, AC-2.8).
- Audit/diagnostics: без credentials, session blobs, OTP/2FA, текста переписки и bot tokens (AC-2.12).
- Unpackaged поставка фазы 1 сохраняется; этот план не возвращает MSIX.

## 3. Рабочие блоки

Оценки: S — 1–2, M — 3–5, L — 6–8 рабочих дней одного разработчика, включая локальные проверки. Зависимости — готовность контрактов/результата. AC ниже — AC-2.x из §12.3; сопоставление поддерживающего блока не означает, что он один закрывает критерий целиком.

### P2-A. User login / session DPAPI foundation — L *(FIRST CODE)*

- [x] P2-A implementation: local masked login, DPAPI session/settings, restore/logout and synthetic tests. See [ADR 0012](adr/0012-p2a-telegram-session-login.md) and [operator steps](ops/TELEGRAM-LOGIN.md). Live account smoke remains manual; P2-H+ remains pending.

- **Deliverable:** пакет WTelegramClient; `api_id` / `api_hash` в app settings (placeholders уже допустимы в UI/store фазы 1 — расширить явно под Telegram user). DPAPI CurrentUser store сессии под `LocalAppData/McpHost` (вне repo). Login / OTP / 2FA через secure local UI/request (**не** MCP tool args). Поверхности статуса: `needs_auth` / connected (и безопасные признаки после успеха). Logout очищает локальный session material. **Ещё нет** list_dialogs / history / search. Тесты с fakes/mocks при blocked network. ADR: session DPAPI + login flow (следующий номер после 0011).
- **Зависимости:** фаза 1 host/settings/tray (готовы на tip).
- **Приёмка:** AC-2.1 (основа); вклад в AC-2.7 (отзыв сессии → needs_auth без падения host), AC-2.12.

### P2-B. Telegram API single-flight gate — M

- [x] P2-B implementation: shared async API gate, queue depth and safe last-error status, FLOOD_WAIT/timeout outcomes, fake-only tests. See [ADR 0013](adr/0013-p2b-telegram-api-gate.md). P2-H and later blocks remain pending.

- **Deliverable:** mutex/queue, оборачивающий **все** вызовы Telegram API (user сейчас; bot позже переиспользует). Параллельных TG-запросов нет; ожидающие — async в очереди. Status fields: queue depth, last error code/message (**без** secrets). FLOOD_WAIT / timeout мапятся в безопасные outcomes/status, host не завершается.
- **Зависимости:** P2-A (клиент/session lifecycle есть куда вешать gate).
- **Приёмка:** AC-2.7; основа DECISION 1 / P2-H.

### P2-C. Модуль `telegram_user` + get_me / connection_status — M

- [x] P2-C implementation: flagged `telegram_user` registry module, scoped get_me/status tools, host status wiring, safe identity projection and fake-only tests. See [ADR 0014](adr/0014-p2c-telegram-user-module.md). P2-H+ remains pending.

- **Deliverable:** enable flag модуля `telegram_user`; tools `telegram_user_get_me`, `telegram_user_get_connection_status`. Телефон по умолчанию не возвращать. Disabled/unavailable — явные ошибки registry, без фиктивного успеха.
- **Зависимости:** P2-A, P2-B.
- **Приёмка:** часть AC-2.2 (get_me); AC-2.7/2.12 (status без session details).

### P2-D. `telegram_user_list_dialogs` — M

- [x] P2-D implementation: paged main/archived dialog listing, opaque connection-owned cursor, safe peer projection and errors, fake-only tests. See [ADR 0015](adr/0015-p2d-list-dialogs.md). P2-H+ remains pending.

- **Deliverable:** tool с limit/cursor/folder filter; peer id/type, title, unread; без message preview по умолчанию. Недоступный/чужой peer — безопасная ошибка.
- **Зависимости:** P2-C.
- **Приёмка:** часть AC-2.2, AC-2.3.

### P2-E. `telegram_user_get_history`, `telegram_user_get_message` — L

- [x] P2-E implementation: bounded peer-scoped history and single-message reads, safe media metadata, opaque cursors, UTC date bounds and fake-only tests. See [ADR 0016](adr/0016-p2e-history-get-message.md). P2-H+ remains pending.

- **Deliverable:** history от новых к старым с cursor/date bounds; get_message по peer + message_id. `access_hash` только internal. Бинарные вложения не скачивать в v1. Не mark_read.
- **Зависимости:** P2-D.
- **Приёмка:** часть AC-2.2, AC-2.3.

### P2-F. `telegram_user_search_messages` — M

- [x] P2-F implementation: peer-scoped search, bounded cursor/date filters, explicit incomplete flag, safe projection and fake-only tests. See [ADR 0017](adr/0017-p2f-peer-search.md). P2-H+ remains pending.

- **Deliverable:** поиск **внутри** peer (не глобальный); query, date bounds, limit, cursor; неполная выдача обозначается явно.
- **Зависимости:** P2-E.
- **Приёмка:** часть AC-2.2, AC-2.3.

### P2-G. Per-chat read allowlist (settings UI) — M

- [x] P2-G implementation: app-settings read/write peer lists, Telegram peer checkboxes, fail-closed read enforcement and fake-only tests. See [ADR 0018](adr/0018-p2g-read-allowlist.md). P2-H+ remains pending.

- **Deliverable:** UI галочек (чаты/пользователи) в app settings; enforcement на всех read tools (list/history/message/search). Пустой/незаданный allowlist — политика по умолчанию явно задокументировать (безопасный default: deny или «только явно отмеченные» — зафиксировать в ADR/chunk). Write allowlist заложить в модель settings, enforcement write — позже.
- **Зависимости:** P2-D (нужен список диалогов для UI); enforcement на P2-C…F.
- **Приёмка:** AC-2.3 (сужение доступа); вклад §13 «ограничения user-read по чатам».

### P2-H. Updates cache + MCP getUpdates path — L

- **Deliverable:** cache + on-demand fetch по DECISION 1 (TTL 24h с last access); путь MCP getUpdates / эквивалент **primarily for bot consumers**; переиспользовать gate P2-B. Нет второго consumer одного bot token (задел под AC-2.10). Dedup update id на уровне cache — минимально; полная Hermes queue — позже.
- **Зависимости:** P2-B; для bot-side — стык с P2-I.
- **Приёмка:** AC-2.10 (ownership/polling model); поддержка AC-2.7.

### P2-I. Bot later: credentials, get_me/status/send — L *(после user-read DoD)*

- **Deliverable:** bot credentials в app settings (отдельно от user); tools `telegram_bot_get_me`, `telegram_bot_get_status`, `telegram_bot_send_message` с outbound allowlist и idempotency_key. Отдельные tokens Hermes vs Grok — конфигурационно развести, один consumer на token. User-history bot не отдаёт.
- **Зависимости:** user-read DoD (P2-A…G минимум; P2-H рекомендуется); P2-B gate.
- **Приёмка:** AC-2.8; основа AC-2.12 для send; задел AC-2.4–2.6 паттернов idempotency (для bot); AC-2.9/2.11 — вне полного закрытия этого chunk (Hermes jobs / Grok adapter — follow-up).

**Отложено после P2-I (всё ещё фаза 2 по ТЗ, не этот первый проход):** `telegram_user_send_message` + user write allowlist (AC-2.4–2.6), полная Hermes job queue (AC-2.9), Grok local adapter routing (AC-2.11).

## 4. Порядок выполнения

Критический путь: **P2-A → P2-B → P2-C → P2-D → P2-E → P2-F → P2-G** (user-read DoD) → **P2-H** → **P2-I**.

```mermaid
flowchart TD
  A[P2-A Login/session DPAPI] --> B[P2-B Single-flight gate]
  B --> C[P2-C Module + get_me/status]
  C --> D[P2-D list_dialogs]
  D --> E[P2-E history/get_message]
  E --> F[P2-F search_messages]
  D --> G[P2-G Read allowlist UI]
  F --> G
  B --> H[P2-H Updates cache]
  G --> H
  G --> I[P2-I Bot credentials/send]
  H --> I
```

Правила:

1. Код начинать с **P2-A**; без стабильной session/DPAPI не наращивать tools.
2. Любой TG I/O только через gate P2-B.
3. Bot (P2-I) не стартует до user-read DoD.
4. Локальные commits по chunk; **no push**; не вызывать Codex `/usage` reset.
5. Office/Playwright не смешивать с веткой Telegram.

## 5. Матрица приёмки

| Критерий из §12.3 | Доказательство / evidence | Блоки |
| --- | --- | --- |
| AC-2.1 | Secure login UI; после рестарта session restore; credentials не в MCP args/logs; logout → needs_auth. | A |
| AC-2.2 | get_me, list_dialogs, get_history, search_messages с пагинацией/cursor на тестовом аккаунте или recorded fakes + один live smoke. | C, D, E, F |
| AC-2.3 | Выдача ⊆ доступ аккаунта ∩ read allowlist; недоступный peer — безопасная ошибка. | D, E, F, G |
| AC-2.4 | User send allowlist / scope / write flag — **отложено** (post P2-I user-send chunk). | — (later) |
| AC-2.5 | Idempotency user send — **отложено**; паттерн частично отрабатывается на bot send в P2-I. | I (partial/bot) |
| AC-2.6 | OUTCOME_UNKNOWN без blind retry — **отложено** для user send; bot path учитывает тот же принцип. | I (partial/bot) |
| AC-2.7 | FLOOD_WAIT, timeout, revoke session видны в status; host жив. | A, B, C |
| AC-2.8 | Независимые bot/user credentials; bot не отдаёт user-history. | A, I |
| AC-2.9 | Hermes sender/chat + dedup jobs — **follow-up** после P2-I. | H (dedup seed), I |
| AC-2.10 | Один consumer updates на token; модель ownership = on-demand cache, не dual long-poll. | H, I |
| AC-2.11 | Grok через локальный адаптер — **follow-up** после P2-I. | I (token separation only) |
| AC-2.12 | Send без аудита запрещён (когда send появится); secrets/переписка не в logs на всём пути. | A–I |

Для каждого AC в приёмке фазы: предусловие, шаги, ожидаемый результат, pass/fail, ссылка на evidence, даты и коммиты.

## 6. Риски и меры

| Риск | Мера и точка проверки |
| --- | --- |
| Session blob / api_hash / OTP попадают в logs или fixtures | Sanitization с P2-A; synthetic markers only; code review + tests на redaction. |
| Параллельные TG-вызовы ловят FLOOD_WAIT | Обязательный single-flight gate P2-B до любых tools кроме чистого status cache. |
| Фоновый poll конфликтует с Hermes consumer | DECISION 1: нет host long-poll; on-demand + 24h cache; ownership в ADR P2-H. |
| DPAPI CurrentUser теряется при смене профиля Windows | Явный needs_auth + re-login UI; не мигрировать session через env/файлы без защиты. |
| MCP tools начинают принимать phone/OTP «для удобства» | Запрет в контракте tools; login только secure UI; тесты на отказ. |
| access_hash утекает в MCP responses | DTO mapping review в P2-D/E; contract tests. |
| Read allowlist забыт на одном tool | Central policy hook + table-driven tests на каждый read tool. |
| Bot token один на Hermes и Grok | Settings: раздельные tokens; status показывает ownership; AC-2.10. |
| Scope creep в Office/Playwright | Явный out of scope; отдельные фазы. |

## 7. Решения и отложенные вопросы

Закрыто этим планом / DECISIONS: session at rest = DPAPI CurrentUser; нет фонового long-poll; один TG gate; порядок user-read → bot; secrets = app settings + DPAPI; read/write chat allowlists в UI; отдельные bot tokens Hermes/Grok (конфиг позже).

Отложено (не блокирует P2-A):

- Точная UX-форма secure OTP/2FA (masked dialog vs console) — выбрать в P2-A ADR, WPF tray.
- Default read allowlist: fail-closed (empty/unset denies peer reads), fixed in [ADR 0018](adr/0018-p2g-read-allowlist.md).
- Полный Hermes job state machine и Grok data policy — после P2-I.
- User send (AC-2.4–2.6) — отдельный chunk после bot foundation или сразу после P2-G по приоритету владельца.
- Имя MCP-метода updates (`getUpdates` vs `telegram_bot_get_updates`) — зафиксировать в P2-H ADR.

## 8. Definition of done

**User-read DoD** (можно стартовать P2-I), когда:

- P2-A…P2-G сданы: login/session DPAPI, gate, get_me/status, dialogs, history/message, search, read allowlist UI + enforcement.
- AC-2.1, AC-2.2, AC-2.3, AC-2.7 (в части user), AC-2.12 (read path) имеют воспроизводимый pass и очищенное evidence.
- Нет фонового TG long-poll; все TG-вызовы через gate; secrets/session не в logs.
- ADR session/login и (по готовности) gate/updates ownership записаны.

**Фаза 2 (полный контур ТЗ §12.3)** дополнительно требует P2-H, P2-I и follow-up chunks на user send + Hermes + Grok (AC-2.4–2.6, AC-2.9, AC-2.11) с evidence. Этот план задаёт порядок; закрытие всех AC-2.x = отдельная приёмка после follow-up.

Операционные правила исполнения: **no push**; не сжигать Codex `/usage` reset; tmux session `example-session` (ExampleProject) не трогать; для Codex по McpHost — только tmux `host-session`.
