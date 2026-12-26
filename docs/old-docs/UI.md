# ТЗ: локальный UI McpHost

**Срез:** 6 октября 2026 года. **Статус:** оператор подтвердил, что оконный интерфейс работает. Проблема пустого списка demo tools в MCP Runner исправлена и проверена живым вызовом `demo.list_items` через локальный host. Отдельный формальный протокол всех UI-сценариев ещё не заполнен.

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
- Telegram user read allowlist редактируется галочками для peer type + ID. Список кандидатов можно загрузить через локальную Telegram-сессию оператора; пустой read list означает deny. Названия чатов служат только для отображения. Write list хранится, но пока не управляет несуществующим send tool. Telegram bot можно включить и сохранить токен Hermes в отдельном защищённом поле; Office/Playwright UI остаются disabled до модулей.

## Telegram login

Локальное окно вводит `api_id`, `api_hash`, телефон, OTP и 2FA в маскированные поля. Credentials и session сохраняются вне репозитория с DPAPI CurrentUser; OTP/2FA не сохраняются и не передаются в MCP. Есть opt-in restore, Login/reconnect, Cancel и Logout locally. При отзыве Telegram авторизации status становится `needs_auth`, без автоматического бесконечного re-login. Tray и host используют один session store и эксклюзивный lease: UI должен ясно показывать, когда запущенный tray держит lease и host не может восстановить сессию. Бесшовный handoff пока не реализован.

## MCP JSON runner

Выбор application client profile (operator недоступен), Connect, список разрешённых tools, редактор JSON arguments, Execute, Cancel/Disconnect. Показывать форматированный JSON, correlation_id, elapsed time и safe errors. Невалидный JSON отклоняется до HTTP. Runner не хранит историю чувствительных запросов/ответов, не следует redirects с Bearer и не меняет политики. Закрытие runner освобождает его сессию, не останавливает host.

При включении Demo и сохранении settings создаётся отдельный профиль `local-demo` с `demo:read`, если у действующих клиентских ключей нет такого scope. Runner первым предлагает demo-профиль и поясняет пустой список tools при выборе ключа без `demo:read`. У уже настроенного оператора scope существующего application key был исправлен и `demo.list_items` успешно вызван через Runner.

## Проверки и статус

Оператор подтвердил работоспособность оконного интерфейса. Живой вызов demo через Runner прошёл 6 октября 2026 года. Для формальной приёмки остальных сценариев нужны записи о создании/отзыве ключа и sessions, cancel в runner, Start/Stop/Restart, скрытии окна и выходе tray. Сценарий — [старый DEMO-WINDOW](old-docs/ops/DEMO-WINDOW.md). AC-1.7/1.11 остаются PARTIAL до записи этих результатов. Проверка UI не является блокером для следующих программных блоков Telegram.
