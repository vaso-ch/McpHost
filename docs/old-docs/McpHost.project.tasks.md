<!-- task-editor
version: 3
-->

# Project

<!-- document-meta
{"collapsed_sections":[],"dispatches":[],"document_id":"00000000-0000-4000-8000-000000000211","imports":[],"project_instructions":"","spec_proposals":[]}
-->

<!-- section:id=S-00000000-0000-4000-8000-000000000146 intro_length=994 -->
# A. McpHost — актуальное ТЗ

Срез: 5 октября 2026 года. Статус в каждом документе отделяет готовый код от приёмки на машине оператора.

| Документ | Содержание |
| --- | --- |
| [HOST.md](HOST.md) | . |
| [UI.md](UI.md) | Tray, окна настроек, сессий, Telegram и MCP runner. |
| [mcp/demo.md](mcp/demo.md) | Локальный демонстрационный MCP-модуль. |
| [mcp/telegram-user.md](mcp/telegram-user.md) | Telegram user: login, чтение, allowlist и план отправки. |
| [mcp/telegram-bot.md](mcp/telegram-bot.md) | Telegram bot, updates, Hermes и Grok. |
| [mcp/office.md](mcp/office.md) | Office bridge, Excel и Outlook. |
| [mcp/playwright.md](mcp/playwright.md) | План браузерного модуля. |

[Старые документы](old-docs/README.md) сохранены в `old-docs` для истории решений и результатов прошлых проверок. При расхождении актуальными считаются документы из таблицы выше; прошлые протоколы подтверждают только указанные в них сборки и даты. Безопасный [шаблон настроек](settings.template.json) остаётся рабочим артефактом поставки.
<!-- /section -->
<!-- section:id=S-00000000-0000-4000-8000-000000000217 intro_length=6522 -->
# B. Общая архитектура, транспорт, безопасность, эксплуатация, этапы и статус проекта

**Срез:** 5 октября 2026 года. **Статус:** фаза 1 реализована с незакрытой интерактивной приёмкой; Telegram user read реализован с синтетическими тестами; остальное по модулям указано отдельно. История и подробные прежние протоколы находятся в [old-docs](old-docs/README.md).

## 1. Назначение и границы

McpHost — локальный .NET 10 host для инструментов MCP в Windows-сессии владельца хоста. Один процесс host обслуживает несколько авторизованных клиентов. WPF tray управляет процессом и настройками, stdio shim соединяет клиентов без прямого HTTP Bearer, registry содержит модули и исполняет политики. Переписка, письма, ячейки и страницы считаются недоверенными данными: их содержимое не меняет ключи, flags и права.

Порядок разработки: инфраструктура → Telegram user/bot и локальные интеграции → Office bridge → Excel/Outlook → Playwright. Публичный endpoint, LAN listener, MSIX, Windows Service, произвольные DLL/C# и массовые операции не входят в первую поставку. OpenAI HTTP не является MCP; совместимость Hermes/Grok/Bionic проверяется отдельно.

## 2. Состав и ответственность

| Компонент | Обязанность | Сейчас |
| --- | --- | --- |
| `McpHost` | HTTP MCP, служебные endpoints, composition root, lifecycle | Есть |
| `McpHost.Core` | Registry, настройки, секреты, политики, диагностика, модули | Есть |
| `McpHost.Contracts` | Контракты host и модулей | Есть |
| `McpHost.StdioShim` | Преобразование stdio ↔ HTTP MCP без бизнес-логики | Есть |
| `McpHost.Tray` | WPF UI и локальное управление | Есть; интерактивная приёмка открыта |
| Telegram user | MTProto/WTelegramClient, чтение и позднее отправка | Read есть, send нет |
| Telegram bot | Bot API, updates, send | Нет |
| OfficeBridge | Отдельный net48 процесс с локальным IPC | Нет |
| Playwright | Изолированный browser profile и ограниченные tools | Нет |

Core не зависит от WPF/WinUI/VSTO/COM. Модули регистрируются доверенным composition root; загрузка произвольных DLL не допускается. Сбой внешнего сервиса переводит модуль в недоступное/degraded состояние без остановки host.

## 3. MCP и управление процессом

- MCP 2025-11-25 Streamable HTTP: `http://127.0.0.1:<port>/mcp`, default 17841. Только IPv4 loopback; wildcard, LAN и IPv6 listener запрещены. Конфликт порта даёт отказ без случайного fallback.
- Stateful MCP session принадлежит аутентифицированному клиенту, не заменяет ключ и истекает после 30 минут бездействия. Отзыв ключа прекращает связанные сессии. Объявлять только реально поддержанные capabilities.
- `initialize`, `tools/list`, `tools/call`, пагинация, protocol errors, cancellation и HTTP/SSE framing должны соответствовать выбранному профилю. Неизвестный метод и неверные параметры — protocol errors, ошибки выполнения — безопасные tool results.
- Каждый HTTP-запрос требует Bearer из app settings. Проверяются `Host` и, если есть, `Origin`; неизвестный Origin отклоняется 403. CORS по умолчанию выключен. HTTP-клиенты с Bearer не следуют redirects.
- Stdio shim запускается клиентом как отдельный процесс и подключается только к литералу `127.0.0.1` и `/mcp`; host автоматически не запускает. Ключ берётся из app settings. stdout содержит только UTF-8 JSON-RPC, одно сообщение на строку; диагностика идёт в очищенный stderr. Каждый shim владеет отдельной upstream-сессией. EOF освобождает её по возможности. Разрыв не запускает бесконечных повторов и не повторяет будущую запись автоматически.
- Служебные `GET /status` и `POST /admin/stop` не являются MCP tools. Первый доступен авторизованному application/operator ключу, второй — только operator. Статус разделяет liveness, readiness, порт и состояние каждого модуля. Graceful stop блокирует новые вызовы, ждёт до 15 секунд и освобождает принадлежащие host ресурсы. Один host на пользователя/конфигурацию.

## 4. Registry, результаты и пределы

Каждый модуль объявляет уникальные module/tool IDs, зависимости, JSON schemas, read/write access, Initialize/Start/Stop/GetStatus/Execute/Dispose. Дубли и циклы отклоняются до публикации tools. Доверенный контекст содержит подтверждённый client_id, correlation_id, deadline, cancellation и revision политики; arguments не могут его подменить.

`tools/list` фильтруется по flags и scope, а `tools/call` повторно проверяет их непосредственно перед исполнением. Disabled tool скрыт и при прямом вызове возвращает `MODULE_DISABLED`; enabled, но недоступный модуль — `MODULE_UNAVAILABLE`. Success содержит структурированный результат и correlation_id; write дополнительно operation_id. Коды ошибок: `AUTH_REQUIRED`, `FORBIDDEN`, `RATE_LIMITED`, `TIMEOUT`, `CANCELLED`, `UPSTREAM_UNAVAILABLE`, `OUTCOME_UNKNOWN` и перечисленные состояния модуля. Raw exceptions не выдаются клиенту.

Defaults: deadline 30 с, очередь до 100 ожидающих на модуль, parallelism 8, страница 50/max 100, сообщение/ответ до 1 MiB. Переполнение — безопасная ошибка, без неограниченной очереди. Отмена внешнего действия не доказывает откат.

## 5. Безопасность, конфигурация и аудит

- Настройки и секреты — только в пользовательском `LocalAppData/McpHost` с ACL текущего пользователя. CLI допускает путь к каталогу настроек, но не сами секреты. Env, внешний vault, URL, MCP arguments, git и журналы не являются источником/местом хранения секретов. Шаблон поставки содержит пустые ключи и выключенные внешние flags.
- Ключи генерируются с энтропией не менее 256 бит. Поддерживаются отдельные client_id/scopes, SharedApplication и operator key; clientInfo не является аутентификацией. Сравнение значений устойчиво к timing-анализу. Ротация допускает короткое заданное перекрытие, отзыв действует немедленно. Для application и operator — разные права.
- DPAPI CurrentUser для app keys опционален поверх ACL; Telegram session защищается DPAPI обязательно. Ошибка расшифровки не открывает listener или небезопасный fallback. Reload security политики атомарен; смена порта требует restart.
- Политики write — пересечение key scope, flags, allowlist, доступности аудита и ограничений внешнего сервиса. Внешние модули и write выключены по умолчанию. Канонический peer ID/type используется вместо display name/username. Обычный MCP tool не меняет allowlist.
- Audit содержит UTC, correlation_id, operation_id, client_id, module/tool, outcome, duration и safe code. Никаких ключей, credentials, session material, текста сообщений, запросов поиска или raw exceptions. Write intent записывается до внешнего действия; если аудит недоступен, новая write-операция запрещена. Дефолт хранения: 10 MiB × 10 файлов, до 14 дней, ACL пользователя и повторная очистка экспорта.

<!-- requirement:id=R-00000000-0000-4000-8000-000000000255 -->
## 6. Поставка и эксплуатация

Поставка — unpackaged win-x64 framework-dependent архив с tray в корне, `host/`, `shim/`, документацией и безопасным template. Нужны x64 .NET 10 `Microsoft.NETCore.App`, `Microsoft.AspNetCore.App`, `Microsoft.WindowsDesktop.App`. Пакет не содержит LocalAppData, секретов, сессий, raw logs или MSIX. Обновление устанавливается в новый каталог с сохранением пользовательских настроек вне него; откат использует прежний каталог. Скрипты `scripts/publish-unpackaged.ps1` и `scripts/test-unpackaged.ps1` должны соответствовать текущему составу модулей и документации.

UI показывает Start/Stop/Restart и readiness; закрытие окна не останавливает host, Exit tray и Stop host различаются. Подробности UI — в [UI.md](UI.md). Сбой Telegram/Office не делает `/status` недоступным. Метрики не используют chat/message IDs и пользовательский текст как labels.
<!-- requirement-meta
{"after_length":2,"auto_numbered":true,"body_length":877,"code":"2.2","collapsed":false}
-->
<!-- /requirement -->


<!-- requirement:id=R-00000000-0000-4000-8000-000000000237 -->
## 7. Приёмка и статус

| Этап | Критерии | На 05.10.2026 |
| --- | --- | --- |
| 1: skeleton | AC-1.1–1.12, включая socket bind, auth, shim, registry, UI, поставку | В старом протоколе 10 PASS, 2 PARTIAL: AC-1.7 и AC-1.11 ждут интерактивной демонстрации; это не мешает продолжать код. |
| 2: Telegram | AC-2.1–2.12; user read, user/bot send, updates, Hermes/Grok | P2-A…G есть в коде с fake-тестами; live smoke и полный протокол отсутствуют. Для P2-H добавлен ограниченный in-memory cache с on-demand refresh, но bot API и MCP path ещё не подключены. P2-I и write/integrations открыты. |
| 3: bridge | AC-3.1–3.6: handshake, ACL, совместимость, отказ/перезапуск | Не реализовано. |
| 4: Office | AC-4.1–4.7: Excel/Outlook read, отдельные write права, COM lifecycle | Не реализовано. |
| 5: Playwright | AC-5.1–5.5: контракт, profile/domain policy, cancellation и write gate | Не реализовано. |

Старый [протокол фазы 1](old-docs/acceptance/phase1-protocol.md) и [P2-A evidence](old-docs/acceptance/evidence/2026-09-27-p2a.md) привязаны к 27.09.2026. Проверка 05.10.2026: сборка Release 0 warnings/errors; тесты 252 passed, 1 failed (ACL Telegram test), 2 skipped (DPAPI); четыре новых теста cache проходят. Скрипт unpackaged publish/verify прошёл end-to-end для текущей структуры документации и WTelegram-зависимости, ZIP/manifest проверены. Эти результаты не являются интерактивной приёмкой UI или Telegram и не скрывают красный ACL-тест.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":1440,"code":"2.1","collapsed":false}
-->
<!-- /requirement -->
<!-- /section -->
<!-- section:id=S-00000000-0000-4000-8000-000000000304 intro_length=4187 -->
# C. ТЗ: локальный UI McpHost

**Срез:** 5 октября 2026 года. **Статус:** WPF окна и tray существуют; их интерактивная приёмка на рабочем столе оператора ещё не зафиксирована. Разработка host и модулей продолжается независимо от этой проверки.

## Роль UI

UI — отдельный unpackaged WPF процесс в пользовательской Windows-сессии. Он редактирует app settings, запускает/останавливает один host, отображает безопасный status, проводит локальный Telegram login и выполняет тестовые MCP read-вызовы. Бизнес-логика tools и разрешения выполняются в host/registry. Закрытие главного окна скрывает его, не останавливая host; Exit tray и Stop host — разные действия.

## Главное окно и tray

- Видимые Start, Stop, Restart и действия Settings, Sessions, Telegram session, MCP Runner. Состояния `starting`, `ready`, `stopping`, `stopped`, ошибки порта/второго экземпляра. Повторный Start не создаёт второй listener.
- Показывать настроенный и активный порт, PID, uptime, liveness/readiness, независимые состояния demo, Telegram user, Telegram bot, bridge. Заглушки помечать `disabled`/`not_installed`, а не успехом.
- Start запускает `host/McpHost.exe` без постоянно открытой консоли и ждёт авторизованный `/status`. Stop использует operator key. Restart требует завершившегося Stop. Статус опрашивается каждые 2 с при открытом окне и 10 с в фоне.
- После смены порта UI сообщает о restart; уже запущенный host на прежнем порту остаётся известен текущему tray до остановки. Запрет на сканирование произвольных listeners и остановку чужого процесса.

## Настройки и сессии

- Разделы: endpoint/порт, ключи клиентов и operator/scopes, Origin, flags модулей, runtime limits, audit/protection, безопасные MCP sessions, Telegram peer permissions. Первичная настройка возможна при остановленном host; без application key рабочий listener не стартует.
- Секреты в маскированных полях без reveal/copy/export; Generate создаёт криптографический ключ. Save валидирует полный snapshot, показывает безопасную ошибку и отдельно сообщает, что применяется сразу и что требует restart. Operator key не предлагается как клиентский.
- Sessions показывает client_id, состояние и время истечения MCP-сессий без token/session ID. Отзыв ключа должен сделать прекращение связанных сессий видимым. Telegram-сессия и OTP/2FA — отдельный локальный поток.
- Telegram user read allowlist редактируется галочками для peer type + ID. Список кандидатов можно загрузить через локальную Telegram-сессию оператора; пустой read list означает deny. Названия чатов служат только для отображения. Write list хранится, но пока не управляет несуществующим send tool. Telegram bot/Office/Playwright UI остаются disabled до модулей.

## Telegram login

Локальное окно вводит `api_id`, `api_hash`, телефон, OTP и 2FA в маскированные поля. Credentials и session сохраняются вне репозитория с DPAPI CurrentUser; OTP/2FA не сохраняются и не передаются в MCP. Есть opt-in restore, Login/reconnect, Cancel и Logout locally. При отзыве Telegram авторизации status становится `needs_auth`, без автоматического бесконечного re-login. Tray и host используют один session store и эксклюзивный lease: UI должен ясно показывать, когда запущенный tray держит lease и host не может восстановить сессию. Бесшовный handoff пока не реализован.

## MCP JSON runner

Выбор application client profile (operator недоступен), Connect, список разрешённых tools, редактор JSON arguments, Execute, Cancel/Disconnect. Показывать форматированный JSON, correlation_id, elapsed time и safe errors. Невалидный JSON отклоняется до HTTP. Runner не хранит историю чувствительных запросов/ответов, не следует redirects с Bearer и не меняет политики. Закрытие runner освобождает его сессию, не останавливает host.

## Проверки и статус

Headless тесты settings, host control и runner проходят в предыдущем протоколе. Для формальной приёмки UI нужны реальные клики и наблюдения: создание/отзыв ключа и sessions; connect/list/call/cancel в runner; Start/Stop/Restart, скрытие окна и выход tray. Сценарий — [старый DEMO-WINDOW](old-docs/ops/DEMO-WINDOW.md). До фиксации результата AC-1.7/1.11 и три оконных пункта остаются PARTIAL. Проверка UI не является блокером для следующих программных блоков Telegram.
<!-- /section -->
