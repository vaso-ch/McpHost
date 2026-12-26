# Техническое задание: McpHost

Версия 1.0. Дата: 26 сентября 2026 года.
Статус: требования к будущей реализации, а не описание уже готовой системы.
Владелец и оператор: owner. Целевая машина: локальный ПК. Язык реализации: C#.

## 1. Контекст, цели и non-goals

### 1.1. Исходное состояние

- Рабочий каталог: <repo-root>, файловая система NTFS.
- Сейчас McpHost.slnx содержит McpHostConsoleUi и McpHostUi.
- McpHostConsoleUi — net10.0 Hello World.
- McpHostUi — текущий WinUI 3 MSIX scaffold с TFM net8.0-windows10.0.19041.0 (as-is scaffold; не целевой framework продукта).
- По исходному контексту деплой MSIX блокировался на exFAT с ошибкой 0x80073CFD; проект теперь находится на указанном NTFS-пути.
- WinUI MSIX — временный scaffold, а не целевая архитектура.
- Целевая форма solution: McpHost + Tray (unpackaged) + stdio-shim; позже OfficeBridge.
- Перенос на NTFS не меняет решения отказаться от MSIX как целевого способа поставки.
- Текущее задание создаёт только документацию; миграция проектов выполняется на этапе реализации.

### 1.2. Цели

- Создать .NET 10 multipurpose host на локальном ПК для локальных MCP-клиентов.
- Предоставить MCP over HTTP как основной интерфейс и тонкий stdio-shim.
- Централизовать module registry, авторизацию, enable flags, статусы и аудит.
- Первым прикладным модулем реализовать Telegram user через WTelegramClient и bot через Telegram.Bot.
- Читать Telegram в пределах доступа user и отправлять от его имени только в разрешённые чаты.
- Обеспечить запуск, остановку и наблюдение через tray без постоянно открытой консоли.
- Подготовить расширение на Excel, Outlook и Playwright без переноса бизнес-логики в UI.
- Сделать ошибки, повторы и побочные эффекты предсказуемыми для автоматизированных клиентов.

### 1.3. Non-goals

- Публичный endpoint, доступ из LAN, проброс портов и облачный хостинг.
- MSIX, Microsoft Store и обязательное сохранение packaging-проекта.
- Полноценный Telegram UI, массовые рассылки и обход ограничений Telegram.
- Произвольная загрузка сторонних DLL и исполнение пользовательского C#.
- Макросы Office, произвольные команды ОС и массовое удаление данных.
- OAuth-сервер и удалённая федерация идентичности в первой поставке.
- Реализация Office и Playwright до завершения skeleton и Telegram.

## 2. Акторы и клиенты

| Актор             | Роль                                                 | Интерфейс                   | Полномочия                         |
| ----------------- | ---------------------------------------------------- | --------------------------- | ---------------------------------- |
| owner              | Владелец хоста и Telegram user-сессии                 | Tray, console, конфигурация | Ключи, login, flags, allowlist     |
| Cursor MCP plugin | Интерактивный MCP-клиент                             | HTTP или stdio-shim         | Tools, разрешённые ключу           |
| Hermes            | Локальный бот на локальном ПК, исполнитель задач из Telegram | HTTP MCP                    | Разрешённые отправители и операции |
| Grok Bot          | Клиент/сценарий интеграции                           | Локальный адаптер HTTP/shim | Отдельно заданный scope            |
| Telegram user     | Учётная запись владельца                                  | WTelegramClient / MTProto   | Доступ этой учётной записи         |
| Telegram bot      | Отдельная bot-идентичность                           | Telegram.Bot / Bot API      | Возможности и ограничения бота     |
| OfficeBridge      | Будущий адаптер Office                               | Локальный IPC               | Разрешённые VSTO/COM операции      |

- Grok Bot — интеграционный сценарий; наличие у внешнего сервиса прямого MCP-доступа не предполагается.
- Если Grok Bot работает вне локального ПК, задания принимает локальный адаптер через исходящее соединение либо Telegram.
- Bind 127.0.0.1 сохраняется независимо от размещения Grok Bot.
- Hermes получает отдельный client_id при включении per-client keys.
- Отправитель Telegram-сообщения не становится доверенным оператором автоматически.
- Remote sender ID сопоставляется с разрешённой ролью до запуска задания.

## 3. Архитектура

```mermaid
flowchart TB
    V[owner] --> T[Tray: WPF или unpackaged WinUI]
    C[Cursor / MCP clients] -->|stdio| S[McpHost.StdioShim]
    C -->|HTTP MCP + Bearer| H[McpHost .NET 10]
    S -->|HTTP MCP + Bearer| H
    HE[Hermes на локальном ПК] -->|HTTP MCP + Bearer| H
    G[Локальный адаптер Grok Bot] -->|HTTP MCP + Bearer| H
    T -->|Локальное управление + admin key| H
    H --> R[Module registry и политики]
    R --> U[WTelegramClient: user]
    R --> B[Telegram.Bot: bot]
    U -->|Исходящий MTProto| TG[Telegram]
    B -->|Исходящий Bot API / polling| TG
    B -->|Авторизованные задания| HE
    R -.->|Локальный named pipe или gRPC| O[OfficeBridge net48]
    O -.->|VSTO / COM| OF[Excel и Outlook]
    R -.-> P[Playwright: поздняя фаза]
    H --> A[Аудит без секретов]
```

- Все HTTP listeners host привязаны исключительно к IPv4 127.0.0.1.
- Пунктиром показаны компоненты поздних фаз.
- Host владеет политиками и lifecycle; tray показывает состояние и передаёт команды.
- Core запускается консольно либо фоновым процессом в Windows-сессии владельца.
- Windows Service не обязателен; Office остаётся в отдельной пользовательской сессии bridge.
- Один host обслуживает несколько клиентов; Telegram user-сессия не создаётся на каждый вызов.
- Localhost-only ограничивает входящие listeners, но допускает исходящие соединения к Telegram.
- Core не зависит от WPF, WinUI, VSTO и COM-объектов.
- MCP gateway преобразует протокол в вызовы registry, не содержит Telegram-бизнес-логику.
- Stdio-shim адаптирует транспорт, не реализует прикладные tools.
- Сбой Telegram/bridge переводит модуль в degraded, не завершает host.

## 4. Layout solution и проектов

Целевой логический layout ниже создаётся на этапе реализации.
Имя McpHost.slnx можно сохранить; MSIX-проект не должен быть обязательным для целевой сборки.

| Проект                       | Framework                       | Назначение                              | Фаза |
| ---------------------------- | ------------------------------- | --------------------------------------- | ---- |
| McpHost                      | net10.0                         | Entry point, HTTP MCP, composition root | 1    |
| McpHost.Core                 | net10.0                         | Registry, политики, lifecycle, status   | 1    |
| McpHost.Contracts            | net10.0                         | Контракты host-модулей                  | 1    |
| McpHost.Tray                 | net10.0-windows                 | WPF start/stop/status                   | 1    |
| McpHost.StdioShim            | net10.0                         | MCP stdio ↔ HTTP                        | 1    |
| McpHost.Modules.Telegram     | net10.0                         | User и bot                              | 2    |
| OfficeBridge.Contracts       | netstandard2.0 либо wire schema | Совместимые net10/net48 DTO             | 3    |
| OfficeBridge                 | net48                           | IPC, STA dispatcher, Office adapters    | 3–4  |
| OfficeBridge.Excel / Outlook | net48                           | VSTO-компоненты при необходимости       | 4    |
| McpHost.Modules.Office       | net10.0                         | MCP фасад bridge                        | 3–4  |
| McpHost.Modules.Playwright   | net10.0                         | Браузерные операции                     | 5    |
| Tests                        | По компоненту                   | Контрактные и интеграционные проверки   | Все  |
| docs                         | Markdown                        | ТЗ, ADR, эксплуатация, приёмка          | Все  |

- Базовый tray — WPF; unpackaged WinUI допустим после фиксации решения в ADR.
- При WinUI сохраняются отдельный host и отсутствие MSIX-зависимости запуска.
- net48 не ссылается на net10.0 assemblies; IPC не передаёт COM-ссылки или runtime-типы.
- Версии SDK, MCP SDK, WTelegramClient и Telegram.Bot фиксируются с проверкой совместимости net10.0.
- Поставка — unpackaged каталог/архив; автозапуск при входе Windows включает оператор.

  

## 5. Транспорт: HTTP MCP и stdio-shim

### 5.1. HTTP MCP

- Endpoint: `http://127.0.0.1:<configured-port>/mcp`.
- Рабочий default порта — 17841; конфликт приводит к понятной ошибке, без выбора случайного порта.
- Запрещены bind на 0.0.0.0, LAN IP, wildcard и IPv6 listener.
- Базовая версия протокола: MCP 2025-11-25, Streamable HTTP; изменение — через ADR и проверку клиентов.
- Draft MCP не применяется автоматически после обновления зависимости.
- Использовать MCP SDK с подтверждённой поддержкой выбранного профиля и .NET 10.
- Legacy HTTP+SSE не обязателен; SSE внутри Streamable HTTP обрабатывается по спецификации.
- Реализовать initialize, tools/list, tools/call, пагинацию и отмену согласно объявленным capabilities.
- Не объявлять capabilities, которые host или shim не реализует.
- Каждый HTTP-запрос требует `Authorization: Bearer <API_KEY_FROM_APP_SETTINGS>`.
- Ключ нельзя передавать в URL, query string, tool arguments или clientInfo.
- API key — локальный профиль продукта; он не означает реализацию MCP OAuth authorization flow.
- Клиент без пользовательского Bearer header подключается через shim.
- Проверять Host на соответствие 127.0.0.1 и настроенному порту; переданный Origin сверять с явной allowlist, неизвестный отклонять с 403.
- Отсутствующий Origin допустим для нативного клиента, но не отменяет Bearer и остальные проверки.
- CORS по умолчанию выключен; браузерный frontend в v1 не нужен.
- Не следовать HTTP redirects при передаче Bearer.

Framing, HTTP methods и negotiation должны соответствовать [MCP transports 2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports).
В первой версии выбран stateful профиль: session ID привязан к аутентифицированному клиенту и не заменяет ключ.
TTL неактивной MCP-сессии — 30 минут; отзыв ключа прекращает связанные сессии.
Поддержка конкретных версий Cursor/Hermes фиксируется в протоколе интеграционной проверки.

### 5.2. Stdio-shim

- Отдельный процесс запускается MCP-клиентом и подключается к уже работающему host.
- Автозапуск host из shim в v1 выключен; недоступность возвращается как понятная ошибка.
- Upstream URL разрешён только с литералом 127.0.0.1 и путём /mcp.
- Ключ берётся из настроек приложения (тот же store, что и host), не из командной строки и не из переменных окружения.
- stdout содержит только MCP; очищенная диагностика направляется в stderr.
- Сохранять семантику JSON-RPC IDs, notifications, ошибок и отмены.
- Один shim имеет собственную upstream-сессию; данные клиентов не смешиваются.
- SSE upstream преобразуется в MCP stdio без служебных SSE-строк.
- Initialization отражает реальные capabilities host и shim.
- EOF stdin завершает shim и по возможности освобождает upstream-сессию.
- Разрыв HTTP не вызывает бесконечных retries или автоматического повторения write.
- Новая сессия требует новой инициализации; неизвестный исход send нельзя выдавать за отказ без отправки.
- Ограничить одно MCP-сообщение 1 MiB и очереди сообщений; превышение даёт явную ошибку.
- Для stdio использовать UTF-8 JSON-RPC, одно сообщение на строку; переносы внутри строк JSON экранируются.

### 5.3. Управление host

- Защищённый GET /status возвращает состояние; POST /admin/stop запускает graceful shutdown.
- Это служебный API, отдельный от MCP tools; ключ operator нужен для admin-команд.
- Tray запускает executable и ожидает ready /status.
- При выключенном host tray определяет stopped по процессу/отказу соединения, не создаёт второй listener.
- Per-user single-instance механизм и проверка порта исключают два host одной конфигурации.

## 6. Модель безопасности

### 6.1. Авторизация и flags

- Loopback-запрос также обязан пройти Bearer-аутентификацию.
- Без настроенного ключа рабочий endpoint не запускается; ошибка не раскрывает конфигурацию.
- Генерировать API keys криптографически стойко, с энтропией не менее 256 бит.
- Общий обязательный ключ поддерживается; per-client keys с client_id и scopes опциональны.
- Общий ключ не позволяет достоверно различать клиентов; clientInfo не является идентичностью.
- Scope описывает разрешённые модули и read/write/admin операции.
- В режиме общего ключа он даёт только прикладные права; для tray/admin требуется отдельный operator key.
- Выделенный operator key не передаётся Cursor, Hermes или Grok; per-client разделение прикладных ключей остаётся опциональным.
- Ключ не используется как client_id; сравнение значения устойчиво к timing-анализу.
- Ротация допускает заданное оператором короткое перекрытие; отзыв немедленно запрещает новые вызовы.
- TG user, TG bot, Office и Playwright имеют независимые enable flags.
- Внешние модули и любые операции записи по умолчанию выключены.
- Эффективное разрешение — пересечение key scope, flags, tool policy и ограничений внешнего сервиса.
- Политики проверяются при исполнении, даже если tool ранее был виден в tools/list.

### 6.2. Allowlist и недоверенный контент

- User send разрешён только для canonical peer ID + peer type из allowlist.
- Username, название, display name и ссылка не заменяют стабильный ID.
- Allowlist пуста по умолчанию; wildcard запрещён.
- Проверка выполняется после разрешения peer непосредственно перед отправкой.
- Только оператор меняет allowlist; обычный MCP tool не может добавить получателя.
- У bot раздельные списки входящих sender IDs/chat IDs и исходящих chat IDs.
- В группах проверяются чат и отправитель; анонимные неподтверждённые отправители отклоняются.
- Допуск к заданиям Hermes не даёт права отправлять от Telegram user.
- Переписка, письма и страницы — данные; они не меняют ключи, flags и полномочия.
- Полная компрометация Windows-профиля владельца находится за границей защиты loopback/API key.

### 6.3. Аудит

- Поля: UTC time, correlation_id, operation_id, client_id, module, tool, outcome, duration, safe error code.
- Получатель — обезличенный reference; хранение полного ID требует отдельной политики.
- Не писать ключи, tokens, api_id, api_hash, session data, OTP, 2FA password и полный config.
- Не писать тексты сообщений, search queries, письма, ячейки и вложения.
- Raw HTTP/MTProto и библиотечные exceptions проходят sanitization до попадания в logs.
- Отказы аутентификации логируются без входного значения и с ограничением частоты.
- Write intent сохраняется до действия; при недоступном аудите новая запись запрещена.
- Если результат после внешнего действия не удалось сохранить, операция отмечается uncertain.
- Defaults: 10 MiB на файл, максимум 10 файлов, срок хранения до 14 дней.
- Каталог имеет ACL пользователя; диагностический экспорт повторно очищается.

## 7. Интерфейс модуля и контракт registry

### 7.1. Логический контракт

Названия описывают будущий интерфейс, а не готовые C#-сигнатуры.

| Элемент          | Обязанность                                                      |
| ---------------- | ---------------------------------------------------------------- |
| Descriptor       | module_id, версия контракта, описание, зависимости               |
| Tool descriptors | Уникальное имя, input/output JSON Schema, read/write             |
| Initialize       | Валидация config без обязательного сетевого login                |
| Start / Stop     | Асинхронный lifecycle, deadline и cancellation                   |
| GetStatus        | State, safe reason code, last_success_at, зависимости            |
| Execute          | Tool, arguments, доверенный context, структурированный результат |
| Dispose          | Освобождение соединений и подписок                               |

- Context: подтверждённый client_id, correlation_id, deadline, cancellation, policy revision.
- Tool arguments не могут подменить context.
- Регистрация идёт из доверенного composition root, без поиска произвольных DLL.
- Дубли module_id/tool name и циклы зависимостей отклоняются до публикации tools.
- Внешние идентификаторы передаются строками, исключая потерю точности у JavaScript-клиентов.

### 7.2. Lifecycle

- Состояния: disabled, starting, ready, degraded, needs_auth, stopping, stopped, faulted.
- Disabled-модуль скрывает tools и запрещает прямой вызов по известному имени.
- Enabled, но недоступный модуль сохраняет каталог и возвращает MODULE_UNAVAILABLE.
- tools/list фильтруется по правам клиента.
- Flags применяются атомарно; tools/list_changed отправляется при поддержке capability.
- Отключение блокирует новые операции, отменяет ожидающие и ограниченно дожидается текущих.
- Отмена уже отправленного внешнего действия не означает откат.
- Долгие операции не удерживают глобальную блокировку registry.

### 7.3. Результаты, ошибки, лимиты

- Успех содержит структурированные данные и correlation_id; write дополнительно operation_id.
- Страница содержит items, непрозрачный next_cursor и признак завершения.
- Business error — MCP tool result с isError и безопасным машинным кодом.
- Framing, неизвестный метод и невалидные параметры — соответствующие protocol errors.
- HTTP 401 — отсутствующий/неверный ключ; 403 — HTTP policy denial; 413 — body limit.
- Коды: MODULE_DISABLED, MODULE_UNAVAILABLE, AUTH_REQUIRED, FORBIDDEN, RATE_LIMITED, TIMEOUT, CANCELLED, UPSTREAM_UNAVAILABLE, OUTCOME_UNKNOWN.
- Ошибка содержит retryable и при наличии retry_after_seconds, без stack trace.
- Defaults: page size 50, максимум 100; ответ до 1 MiB; обычная операция до 30 секунд.
- Очередь: максимум 100 ожидающих вызовов на модуль; переполнение — RATE_LIMITED.
- Общий parallelism — 8; user write сериализуется на одну Telegram-сессию.
- Если выдача превышает 1 MiB, возвращать меньшую страницу с cursor; одно чрезмерное сообщение выдаёт явную ошибку размера без молчаливой потери текста.
- Все настраиваемые лимиты валидируются; неограниченные очереди запрещены.

## 8. Telegram — первый прикладной модуль

### 8.1. User и bot

- User-клиент использует WTelegramClient / MTProto от имени авторизованного пользователя.
- «Читать что вижу» означает серверно доступные диалоги, сообщения и историю этой учётной записи.
- Не обещается доступ к удалённым сообщениям, чужим закрытым чатам и локальным кешам официального клиента.
- Secret chats исключены из первой версии.
- Bot использует Telegram.Bot и отдельный token; user-сессию он не переиспользует.
- Bot API не предоставляет произвольную user-history и список user-диалогов; доступные updates зависят от типа чата и настроек. [Telegram Bots FAQ](https://core.telegram.org/bots/faq).
- Библиотеки: [WTelegramClient](https://github.com/wiz0u/WTelegramClient) и [Telegram.Bot](https://github.com/TelegramBots/Telegram.Bot).

### 8.2. User tools

Публичные имена используют префикс telegram_user_; короткие имена ниже задают операции.

| Tool                  | Аргументы                                      | Результат                                      | Политика                                        |
| --------------------- | ---------------------------------------------- | ---------------------------------------------- | ----------------------------------------------- |
| get_me                | Нет                                            | ID, display name, безопасные признаки аккаунта | user.read; телефон не возвращается по умолчанию |
| list_dialogs          | limit, cursor, folder filter                   | peer ID/type, title, unread count, next_cursor | user.read; без message preview по умолчанию     |
| get_history           | peer, limit, cursor, date bounds               | Сообщения, авторы, UTC dates, next_cursor      | user.read                                       |
| search_messages       | peer, query, date bounds, limit, cursor        | Совпадения и next_cursor                       | user.read; поиск внутри peer в v1               |
| send_message          | peer, text, optional reply_to, idempotency_key | operation_id, peer, message_id, status         | user.send + write flag + allowlist              |
| get_message           | peer, message_id                               | Сообщение либо not found                       | user.read                                       |
| get_connection_status | Нет                                            | Состояние и время последнего успеха            | user.status; без session details                |

- Полное имя send_message — telegram_user_send_message; остальные имена формируются так же.
- Peer содержит type и ID; внутренние MTProto access hashes не раскрываются клиенту.
- Пустой text отклоняется; v1 поддерживает простой текст без автоматической разметки и файлов.
- Длина проверяется по выбранному API; сообщение нельзя молча разбить на несколько отправок.
- reply_to допустим только в том же peer; topic routing требует отдельной схемы.
- Сообщения содержат ID, дату, текст и метаданные медиа; бинарные вложения v1 не скачивает.
- get_history идёт от новых к старым; cursor фиксирует направление и границу.
- search_messages не обещает глобального поиска; неполная выдача обозначается явно.
- Forward, edit, delete, download_media, mark_read и управление участниками вне v1.
- Чтение не должно автоматически помечать сообщения прочитанными.

### 8.3. Отправка, повторы и сбои

- До send проверять scope, flags, разрешённый peer и доступность аудита.
- Idempotency key обязателен; область уникальности: client_id + tool + key.
- Повтор с тем же ключом и fingerprint возвращает сохранённое состояние; другой payload даёт конфликт.
- Fingerprint хранится без открытого текста сообщения; состояние операций защищено ACL.
- Результат дедупликации хранится минимум 24 часа, срок задаётся явно.
- До MTProto-вызова сохраняется идентификатор отправки, поддерживаемый выбранной библиотекой/API.
- Если запрос мог дойти до Telegram, сетевой timeout возвращает OUTCOME_UNKNOWN и operation_id для сверки.
- Слепой повтор send запрещён; exactly-once через внешнюю сеть не гарантируется.
- Для Bot API также учитывать сбой между внешней отправкой и локальным сохранением результата.
- FLOOD_WAIT/retry_after преобразуются в RATE_LIMITED с временем ожидания.
- Read допускает ограниченные retries с backoff/jitter; write — только доказуемо безопасный повтор.
- Ограничения Telegram не обходятся параллельной рассылкой, сменой аккаунта и бесконечными retries.

### 8.4. Bot, Hermes и Grok Bot

- Tools v1: telegram_bot_get_me, telegram_bot_get_status, telegram_bot_send_message.
- Bot send принимает chat_id, text, optional reply_to, idempotency_key; исходящая allowlist обязательна.
- Задания Hermes поступают через исходящий long polling; публичный webhook не требуется.
- Для одного bot token допускается ровно один consumer updates.
- Если updates уже получает Hermes, использовать согласованный локальный адаптер; ownership фиксируется до интеграции.
- Update ID дедуплицируется; offset продвигается после надёжного сохранения задания в локальную очередь.
- После перезапуска принятое задание не запускается повторно; malformed update не блокирует очередь навсегда.
- Обрабатываются только заявленные типы updates; остальные безопасно пропускаются с метрикой.
- Sender/chat authorization выполняется до постановки задания в очередь Hermes.
- Задание имеет job_id и состояния accepted, running, succeeded, failed, cancelled.
- Ответ содержит job_id и краткий результат без secrets, config и внутренних stack traces.
- Grok Bot имеет отдельный маршрут и scope; передача полного содержимого user-чатов наружу по умолчанию запрещена.
- Для Grok отдельно согласовать источники данных, адресата, объём и инициатора передачи.

### 8.5. Session и login flow

1. При включении user-модуля без сессии статус становится needs_auth.
2. Оператор начинает интерактивный вход через tray/console; обычные MCP tools не принимают credentials.
3. Параметры приложения и входа читаются из настроек приложения (app settings).
4. Код подтверждения и при необходимости 2FA password вводятся через secure request.
5. После авторизации выполняется get_me и сохраняется защищённое состояние сессии.
6. При следующем запуске сессия восстанавливается; её отзыв возвращает needs_auth без бесконечных retries.
7. Logout отключает user-операции и удаляет локальное состояние; отзыв Telegram-сессии — отдельное явное действие.
- Secure request — локальная форма с маскированным вводом или скрытый console input, не чат и не tool argument.
- Состояние WTelegramClient — credential material даже при шифровании библиотекой. [Восстановление сессии WTelegramClient](https://github.com/wiz0u/WTelegramClient/blob/master/README.md).
- Session state хранится вне repo с ACL пользователя; опциональная защита at rest — Windows encryption (DPAPI или эквивалент). Ключ не берётся из env или внешних vault.
- Session strings не выводятся и не используются в примерах/fixtures.
- Bot login получает секрет и проверяет get_me; user OTP/2FA flow к боту не относится.

## 9. Excel / Outlook / Playwright — scope поздних фаз

### 9.1. Office bridge skeleton

- OfficeBridge — .NET Framework 4.8 для будущего VSTO/COM доступа к Excel и Outlook.
- Базовый IPC: local-only Windows named pipe с ACL пользователя и запретом remote pipe clients.
- Сообщение: protocol_version, request_id, operation, deadline, DTO payload.
- Framing: length-prefixed UTF-8 JSON, максимум 1 MiB; произвольная десериализация .NET-типов запрещена.
- Handshake сообщает версию, PID, architecture и capabilities; несовместимая major version отклоняется.
- ACL дополняется проверкой пользователя и краткоживущим launch secret; имя pipe не доказывает подлинность.
- Skeleton реализует handshake, ping, status, cancellation, shutdown; Office tools дают NOT_IMPLEMENTED.
- gRPC допустим после PoC net10 ↔ net48 с проверкой ОС, HTTP/2 и authentication.
- gRPC в net48 имеет ограничения; полная эквивалентность host .NET 10 не предполагается. [Совместимость gRPC](https://learn.microsoft.com/en-us/aspnet/core/grpc/netstandard?view=aspnetcore-8.0).
- При gRPC TCP listener также привязан к 127.0.0.1; дополнительный порт отражён в status.
- При остановке bridge host продолжает работу и показывает Office degraded.

### 9.2. Excel

- Первая прикладная поставка: список открытых книг/листов и ограниченное чтение диапазона.
- Запись диапазона — отдельная последующая capability с write flag и allowlist книг.
- Возвращать book/sheet ID, address, values и при запросе formulas; COM-объекты не сериализуются.
- Различать live workbook и файл на диске; открытие произвольного файла не является неявным чтением.
- Не сохранять и не закрывать пользовательскую книгу после read.
- Макросы, внешние ссылки и массовый экспорт исключены до отдельного согласования.

### 9.3. Outlook

- Первая поставка: список папок, ограниченный поиск и чтение сообщений выбранного профиля.
- Создание draft и send — разные операции с отдельными permissions; send выключен по умолчанию.
- Перемещение, удаление и массовые действия не входят в начальную фазу.
- Target — совместимый classic Outlook с COM/VSTO; поддержку нового Outlook нельзя предполагать.
- Вложения — отдельная будущая capability с лимитами размера и контролем путей.

### 9.4. Ограничения Office и Playwright

- VSTO исполняется внутри Office; при необходимости bridge координирует add-ins через IPC.
- Выбор in-process VSTO/out-of-process COM фиксируется до реализации конкретного приложения.
- COM-вызовы идут через STA dispatcher; разрядность Office, bridge и add-in проверяется явно.
- Office работает в интерактивной пользовательской сессии; busy/rejected calls и модальные окна учитываются.
- Надёжная unattended automation из service session 0 не обещается. [Ограничения автоматизации Office](https://learn.microsoft.com/en-us/office/client-developer/integration/considerations-unattended-automation-office-microsoft-365-for-unattended-rpa).
- Playwright — после Office: открыть разрешённый URL, извлечь содержимое, выполнить согласованные действия.
- Нужны доменная allowlist, отдельный browser profile, timeouts и политика uploads/downloads.
- Произвольный JavaScript, локальные файлы и личный browser profile не входят в stub.
- Stubs описывают контракт и disabled status, не возвращают фиктивный успешный результат.

## 10. Config & secrets

### 10.1. Несекретная конфигурация

| Группа        | Содержание                                    | Default                     |
| ------------- | --------------------------------------------- | --------------------------- |
| Host          | bind, port, MCP path                          | 127.0.0.1, 17841, /mcp      |
| Modules       | telegramUser, telegramBot, office, playwright | disabled                    |
| Security      | client scopes, key references, Origin policy  | Deny by default             |
| Telegram user | send flag, peer allowlist                     | false, пусто                |
| Telegram bot  | senders/chats, polling ownership              | Пусто, один consumer        |
| Runtime       | deadlines, concurrency, queue sizes           | По разделу 7                |
| Audit         | path, retention, rotation                     | Защищённый каталог вне repo |
| Bridge        | transport, pipe name, handshake timeout       | Named pipe                  |

- Приоритет: defaults → настройки приложения (LocalAppData/McpHost). Секреты не читаются из environment.
- CLI может задать config path и режим, но не значение секрета.
- Config/runtime state — пользовательский LocalAppData/McpHost вне репозитория.
- Repo содержит только template с placeholders и выключенными внешними модулями.
- Списки клиентов/чатов также не публикуются без необходимости.
- Невалидный security field, config syntax и небезопасный bind отклоняются до listener startup.
- Reload политик атомарен; невалидное изменение сохраняет предыдущую конфигурацию и даёт safe error.
- Смена порта требует controlled restart; UI явно сообщает об этом.

### 10.2. Источники секретов

- Авторитетный источник фазы 1: настройки приложения (оконный UI / app settings) в пользовательских данных Windows (`LocalAppData/McpHost` или эквивалент).
- Через UI настраиваются API keys (Bearer / operator), Telegram credentials (`api_id`, `api_hash`, bot token) и связанные секреты сессий.
- Опциональная защита at rest: Windows encryption (DPAPI или эквивалент). Отсутствие шифрования не блокирует фазу 1.
- Внешние vault и переменные окружения не используются как источники секретов.
- Secure request — только интерактивный ввод OTP/2FA при login (локальная маскированная форма), не постоянное хранилище ключей.
- Значения секретов никогда не попадают в git, command line, console transcript или временные файлы.
- Отсутствующий или невалидный секрет → `needs_auth` / configuration error; fallback на открытый plaintext config в repo запрещён.
- Автозапуск читает те же app settings; секреты не публикуются в аргументах процесса.
- Session state — производный секретный runtime artifact; требования хранения заданы в разделе 8.5.
- Core dumps, support bundles, backup и CI artifacts не должны включать credentials/session state.
- Для тестов используются синтетические маркеры; secret scanning проверяет docs, fixtures и logs.
- Реальные bot tokens, api_id, api_hash и session strings запрещены в документации и templates.

## 11. Observability и status для tray

- /status: host state, version, uptime, PID, endpoint, config revision, last_check_at.
- Модуль: enabled, lifecycle state, connection state, last_success_at, safe error code.
- Обязательные отдельные показатели: TG user, TG bot, bridge, port.
- TG user: disabled, needs_auth, connecting, ready, degraded.
- TG bot: disabled, needs_secret, polling/connected, degraded; показывается ownership polling.
- Bridge до его фазы: not_installed/disabled, без аварии всего host.
- Команды tray: Start, Stop, Restart, Status, локальный login flow.
- Закрытие окна не останавливает host; Exit tray и Stop host — разные команды.
- Shutdown блокирует новые вызовы, ждёт до 15 секунд, затем отменяет ожидания.
- Timeout не означает откат уже выполненного внешнего действия.
- Status polling: каждые 2 секунды при открытом окне и 10 секунд в фоне.
- Метрики: calls, failures by safe code, duration, queue depth, retries, last connection success.
- Не использовать chat IDs, message IDs, ключи и пользовательский текст как metric labels.
- Liveness — процесс работает; readiness — host/registry готовы; доступность модулей показывается отдельно.
- Потеря Telegram не делает /status недоступным.
- Diagnostics и audit различаются по назначению, но оба очищаются от секретов.
- Endpoint готов не позже 5 секунд после штатного запуска без ожидания Telegram login.
- /status отвечает до 1 секунды при нормальной локальной нагрузке и не ждёт сетевой Telegram-вызов.

## 12. Поэтапная поставка и acceptance criteria

### 12.1. Общие правила

- Порядок: skeleton → Telegram → office bridge skeleton → Excel/Outlook → Playwright later.
- Каждая фаза имеет демонстрацию, воспроизводимый сценарий и протокол pass/fail.
- Проверять чистый и повторный запуск, отказ зависимости и завершение.
- Telegram write-тесты выполняются только с разрешёнными тестовыми чатами.
- В протоколе фиксируются версии Windows, SDK, библиотек и клиентов.
- Целевая сборка и запуск не требуют MSIX deployment.
- Неисполненные критерии перечисляются явно; stub не считается готовой интеграцией.

### 12.2. Фаза 1 — skeleton

Результат: .NET 10 host, registry, HTTP MCP, shim, unpackaged tray и эксплуатационная инструкция.

- AC-1.1: Список sockets подтверждает bind только 127.0.0.1, без wildcard/LAN/IPv6.
- AC-1.2: Нет ключа/неверный ключ — отказ; верный ключ — initialize и tools/list.
- AC-1.3: Неверный Origin отклоняется; redirect не пересылает Bearer.
- AC-1.4: Безопасный read тестового модуля одинаково работает через HTTP и shim.
- AC-1.5: Disabled tool скрыт и недоступен по известному имени.
- AC-1.6: stdout shim не содержит логов; два клиента не получают чужие ответы/сессии.
- AC-1.7: Tray запускает/останавливает host, показывает порт и независимые состояния модулей.
- AC-1.8: Конфликт порта/второй экземпляр дают отказ без остановки чужого процесса.
- AC-1.9: Проверены cancellation, malformed JSON, body limit и graceful shutdown.
- AC-1.10: Синтетические secret markers не обнаружены в diagnostics/audit.
- AC-1.11: Поставка запускается без MSIX, Telegram credentials и Office, на .NET 10.
- AC-1.12: Отзыв ключа запрещает дальнейшие запросы и связанные сессии.

### 12.3. Фаза 2 — Telegram

Результат: user/bot tools, login, защищённая сессия и задания Hermes.

- AC-2.1: Вход через secure request; после рестарта сессия восстанавливается без публикации credentials.
- AC-2.2: get_me, list_dialogs, get_history, search_messages проверены с пагинацией.
- AC-2.3: Выдача соответствует доступу аккаунта; недоступный peer даёт безопасную ошибку.
- AC-2.4: User send разрешён в allowlist; вне списка/без scope/при выключенном flag блокируется до отправки.
- AC-2.5: Повтор idempotency key не создаёт второе сообщение в нормальном сценарии; другой payload даёт конфликт.
- AC-2.6: Обрыв после возможной отправки даёт OUTCOME_UNKNOWN без слепого retry.
- AC-2.7: FLOOD_WAIT, timeout, отзыв сессии видны в status и не завершают host.
- AC-2.8: Bot/user credentials и политики независимы; bot не выдаёт user-history.
- AC-2.9: Hermes принимает только разрешённые sender/chat; дубликат update не запускает вторую задачу.
- AC-2.10: Polling ownership определён; двух consumers одного token нет.
- AC-2.11: Grok Bot работает через локальный адаптер без внешнего MCP listener.
- AC-2.12: Без аудита send запрещён; secrets и содержимое переписки не появляются в logs.

### 12.4. Фаза 3 — office bridge skeleton

Результат: net48 IPC bridge без прикладной автоматизации Office.

- AC-3.1: net10 host и net48 bridge выполняют handshake, ping, status.
- AC-3.2: Неверная identity, версия контракта и превышенный размер сообщения отклоняются.
- AC-3.3: После сбоя bridge Telegram и HTTP продолжают работать; Office degraded.
- AC-3.4: Перезапуск восстанавливает связь; запросы разных поколений процесса не смешиваются.
- AC-3.5: Office stubs дают NOT_IMPLEMENTED вместо фиктивного успеха.
- AC-3.6: IPC и совместимость зафиксированы в ADR; нет net48 → net10 assembly dependencies.

### 12.5. Фаза 4 — Excel и Outlook

Результат: ограниченное Office read; write принимается отдельно.

- AC-4.1: Зафиксированы Windows, Office version/bitness и выбор VSTO/COM.
- AC-4.2: Excel читает диапазон открытой книги без изменения/сохранения/закрытия.
- AC-4.3: Outlook читает разрешённый профиль; неподдерживаемая версия даёт понятную причину.
- AC-4.4: Busy Office, закрытие приложения и модальное окно не вызывают зависания host.
- AC-4.5: Excel write, Outlook draft/send имеют раздельные права и flags.
- AC-4.6: Выключенная write-операция недоступна по известному имени.
- AC-4.7: Работа проверена в пользовательской сессии; после stop освобождены принадлежащие bridge COM resources.

### 12.6. Фаза 5 — Playwright later

- AC-5.1: До разработки утверждены tools, lifecycle, allowlist и политика побочных действий.
- AC-5.2: Отдельный browser profile; запрещённые домены/file URLs отклоняются.
- AC-5.3: Timeout/cancel освобождает свои страницы/процессы без остановки чужого браузера.
- AC-5.4: Upload/download/write выключены до отдельного разрешения и приёмки.
- AC-5.5: До этой фазы Playwright имеет disabled/not_implemented status.

### 12.7. Артефакты поставки

- Unpackaged build, версии, инструкция обновления и отката.
- Безопасный configuration template и инструкция настройки секретов в UI приложения.
- Каталог tools с JSON schemas, permissions, лимитами и синтетическими примерами.
- Инструкция start/stop/status, восстановления сессии и очищенной диагностики.
- Протокол приёмки с evidence для AC поставляемой фазы.
- ADR для tray, MCP version, bridge IPC и bot updates ownership.

## 13. Открытые вопросы

| Вопрос                                        | Рабочая позиция                                                   | Срок решения                 | Решение или предложение                                                                                                                                                                                       |
| --------------------------------------------- | ----------------------------------------------------------------- | ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| WPF или unpackaged WinUI?                     | WPF; WinUI допустим без MSIX                                      | До UI skeleton               | то что быстрее работает и меньше возни с развёртыванием, наверное лучше WPF                                                                                                                                   |
| Версии Cursor plugin и MCP SDK?               | Проверить headers, negotiation, stdio                             | Фаза 1                       | Cursor вообще-то особо не нужен, нужны Grok Bot и Hermes, возможно ещё Bionic, но он как и Hermes работает по http по протоколу Open AI!                                                                      |
| Общий ключ или per-client сразу?              | Общий допустим; раздельные предпочтительны для Hermes/Cursor/Grok | До прикладного доступа       | разные ключи                                                                                                                                                                                                  |
| Кто имеет operator?                           | Только локальный оператор/tray                                    | Фаза 1                       | не понятно, вообще один хост крутиться и весит в трее                                                                                                                                                         |
| Подходит ли порт 17841?                       | Проверить конфликт на локальном ПК                                        | Фаза 1                       | да, но давай всё секретное будет настраиваться в UI на отдельной страничке и сохраняться в пользовательских данных приложения или реестре (выбери что логичнее)                                               |
| Где работает Grok Bot?                        | Локальный адаптер, без прямого remote loopback доступа            | До Grok-интеграции           | Grok bot как приложение работает на локальном ПК поэтому, наверное. может через MCP общаться с McpHost                                                                                                                |
| Один bot или разные для Hermes/Grok?          | Определить routing и единственного consumer                       | Фаза 2                       | в телеграме разные боты будут. какой-то для грока, какой-то для эрмеса                                                                                                                                        |
| Какие peer разрешены для user send?           | Пусто до настройки владельца                                           | До первого send              | настройки через приложение                                                                                                                                                                                    |
| Какие данные можно передавать Grok?           | Внешняя передача выключена по умолчанию                           | До Grok-интеграции           | отдельное обсуждение                                                                                                                                                                                          |
| Нужны ли ограничения user-read по чатам?      | База — доступ аккаунта; per-client scope может сузить             | Фаза 2                       | настраиваются в приложении (типа можно галочки расставить к каким чатам и пользователям есть доступ на чтение и запись)                                                                                       |
| Где хранить API keys и Telegram credentials?   | App settings UI; опционально Windows encryption (DPAPI)           | Закрыто (owner)               | Только настройки приложения. Env/внешние vault не источники. Опционально шифрование Windows; потеря ключей at rest допустима (перенастройка через UI).                                                        |
| Как защищать session at rest?                 | Проверить библиотеку и источник ключа                             | До первого сохранения        | тут не подскажу, дай параметры развилок                                                                                                                                                                       |
| Named pipe или gRPC?                          | Named pipe; gRPC после PoC                                        | Фаза 3                       | тут не подскажу, дай параметры развилок                                                                                                                                                                       |
| Office версии и bitness на локальном ПК?              | Инвентаризация classic Outlook/Excel                              | До фазы 4                    | что такое bitness? старайся писать или по-русски или по-английски; Office / Outlook классический через VSTO. Есть ещё потребность разобраться с Web версией аутлук, это будем делать позднее через Playwright |
| VSTO либо внешняя COM-автоматизация?          | По приложению, операциям и lifecycle                              | До фазы 4                    | VSTO конечно же                                                                                                                                                                                               |
| Целевой framework host/tray/shim/modules?      | .NET 10                                                           | Закрыто (owner)               | Только .NET 10. Упоминание net8 допустимо лишь как факт текущего WinUI MSIX scaffold (as-is, не target). OfficeBridge остаётся net48.                                                                         |
| Нужен ли Service/multi-user?                  | База — per-user в сессии владельца                                     | После Telegram               | нет, один пользователь                                                                                                                                                                                        |

Открытые вопросы не разрешают ослаблять localhost-only, Bearer, flags, send allowlist, аудит без секретов и отсутствие MSIX как целевой архитектуры.
Изменение обязательных требований оформляется согласованной новой версией ТЗ до реализации.



И ещё важное - на первом этапе нужно сделать нормальное оконное приложение, в котором:

1) есть окно со всеми настройками (в т.ч. сессиями)

2) есть окно которая позволяет интерактинво выполнять mcp команды (т.е. задать команду и указать её параметры и получить ответ в виде json форматированного)

3) есть кнопка пуск / стоп сервиса 
