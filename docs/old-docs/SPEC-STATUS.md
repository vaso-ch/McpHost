# McpHost: единое ТЗ и статус исполнения

**Срез:** 4 октября 2026 года, текущая рабочая копия `<repo-root>`.  
**Назначение:** единая точка входа для требований, фактической реализации, приёмки и оставшейся работы. Исторические планы, ADR и протоколы сохранены как источники доказательств. Их формулировки «будущая реализация» и «пока нет Telegram tools» относятся к моменту написания и не описывают весь текущий код.

## 1. Правила чтения статуса

| Обозначение | Значение |
| --- | --- |
| **Реализовано** | Функция найдена в текущем коде и покрыта автоматическими проверками; это не равнозначно приёмке на машине оператора. |
| **Частично** | Есть код или прежние доказательства, но обязательная проверка либо часть поведения отсутствует. |
| **Не реализовано** | В коде есть максимум настройки, заглушка или план. |
| **Не подтверждено** | По документам или текущему запуску нельзя доказать критерий. |

При конфликте требований исходным документом остаётся [ТЗ](TZ-McpHost.md); принятые уточнения фазы 2 находятся в [плане Telegram](PLAN-phase2.md) и [ADR 0012–0018](adr/0012-p2a-telegram-session-login.md). Статус ниже основан на файлах текущей рабочей копии и запуске тестов, а не только на отметках планов. Старые протоколы относятся к запуску **27 сентября 2026 года**, текущая проверка — к дате этого среза.

## 2. Цель, границы и архитектура

McpHost — локальный многомодульный host на .NET 10 для MCP-клиентов в Windows-сессии владельца. Основной интерфейс — MCP 2025-11-25 Streamable HTTP на `http://127.0.0.1:17841/mcp` (порт настраивается), дополнительный — отдельный stdio shim к уже работающему host. Оконный WPF tray настраивает и управляет host; бизнес-логика и политики находятся в host/core. Данные и секреты живут в пользовательском `LocalAppData/McpHost`, поставка — unpackaged каталог/ZIP без MSIX. Публичный/LAN listener и произвольная загрузка модулей не входят в продукт.

Целевой порядок поставки: **1 — инфраструктура; 2 — Telegram user/bot и интеграции; 3 — IPC bridge для Office; 4 — Excel/Outlook; 5 — Playwright**. Office, браузер, Windows Service, массовые операции и публичный webhook не входят в текущий реализованный контур. Протокол OpenAI HTTP сам по себе не является MCP: Hermes, Grok и Bionic требуют отдельной проверки совместимости или адаптера.

Текущий [solution](../McpHost.slnx) содержит `McpHost`, `McpHost.Core`, `McpHost.Contracts`, `McpHost.Tray`, `McpHost.StdioShim` и тесты. Старые `McpHostUi`/`McpHostConsoleUi` в рабочей копии удалены, но это уже существующие незакоммиченные изменения; этот документ их не меняет. Telegram user реализован внутри `McpHost.Core`, отдельного проекта `McpHost.Modules.Telegram` пока нет. [MCP ASP.NET Core 2.2.0](../McpHost/McpHost.csproj) и [WTelegramClient 4.4.9](../McpHost.Core/McpHost.Core.csproj) закреплены; Telegram.Bot не подключён.

## 3. Обязательные требования и текущий результат

| Область ТЗ | Требование / критерий готовности | Текущий статус и основание |
| --- | --- | --- |
| Транспорт | Только IPv4 loopback, настроенный порт и `/mcp`; initialize, tools/list/call, поддерживаемые сессии и отмена; без случайного порта при конфликте. | **Реализовано в коде.** [Gateway](../McpHost/McpGateway.cs), [настройки](../McpHost.Core/Settings/SettingsModels.cs), [GatewayTests](../Tests/McpHost.Tests/GatewayTests.cs). Фактический socket проверялся в [протоколе фазы 1](acceptance/phase1-protocol.md). |
| Авторизация HTTP | Bearer на каждом запросе; app/client ключи и отдельный operator key; Host/Origin, CORS и redirects; отзыв ключа завершает сессии. | **Реализовано в коде.** [Gateway](../McpHost/McpGateway.cs), [SettingsService](../McpHost.Core/Settings/SettingsService.cs), тесты gateway/shim. Внешние клиенты не проверены. |
| Stdio | Отдельный shim с ключом из app settings, изолированной upstream-сессией, чистым stdout, пределом 1 MiB, без автозапуска host и передачи Bearer при redirect. | **Реализовано в коде.** [Shim](../McpHost.StdioShim/StdioBridge.cs), [ShimTests](../Tests/McpHost.Tests/ShimTests.cs). |
| Registry и политики | Дескрипторы/schema, lifecycle, ограниченные очереди и deadlines, фильтрация tools/list, повторная проверка flags/scopes при вызове, безопасные ошибки. | **Реализовано в коде.** [ModuleRegistry](../McpHost.Core/Modules/ModuleRegistry.cs), [RegistryTests](../Tests/McpHost.Tests/RegistryTests.cs). Реально зарегистрированы только demo и Telegram user. |
| Управление и UI | `/status`, operator `/admin/stop`, один host на конфигурацию, tray Start/Stop/Restart, настройки и сессии, JSON runner. | **Частично принято.** Код и headless-тесты есть; интерактивная демонстрация WPF/NotifyIcon на машине оператора не записана. См. [протокол](acceptance/phase1-protocol.md) и [сценарий](ops/DEMO-WINDOW.md). |
| Настройки и секреты | Только app settings; ACL пользователя, masked UI, криптографические ключи, optional DPAPI для ключей; отзыв/ротация; без env/CLI секретов. | **Реализовано в коде, защита в текущем окружении не полностью подтверждена.** [SettingsStore](../McpHost.Core/Settings/SettingsStore.cs), [SettingsWindow](../McpHost.Tray/SettingsWindow.xaml.cs). Текущий тест DPAPI пропущен, Telegram ACL тест упал; подробности в §7. |
| Диагностика и аудит | Структурированные безопасные коды и метаданные без секретов/текстов; защищённое хранение, ротация и очищенный экспорт. Запись запрещать при недоступном аудите. | **Реализовано для текущих read-операций.** [DiagnosticsHub](../McpHost.Core/Diagnostics/DiagnosticsHub.cs), [DiagnosticsTests](../Tests/McpHost.Tests/DiagnosticsTests.cs). Правило отказа от будущего send при отказе аудита ещё не проверяемо: send отсутствует. |
| Поставка | Unpackaged .NET 10 win-x64, скрипты publish/verify, template, установка/откат, без пользовательских данных в архиве. | **Частично принято.** Публикация и проверка архива ранее проходили, но интерактивный запуск tray не принят; это артефакт фазы 1, отдельная актуальная поставка фазы 2 не подтверждена. См. [evidence](acceptance/evidence/2026-09-27-release.md). |
| Telegram user login | Локальный маскированный OTP/2FA, сессия DPAPI CurrentUser, restore/logout, без credentials в MCP. | **Реализовано, live-проверка не подтверждена.** [SessionManager](../McpHost.Core/Telegram/TelegramSessionManager.cs), [TelegramStore](../McpHost.Core/Telegram/TelegramStore.cs), [окно](../McpHost.Tray/TelegramWindow.xaml.cs). Синтетические тесты и [P2-A evidence](acceptance/evidence/2026-09-27-p2a.md); вход в реальный аккаунт не зафиксирован. |
| Telegram API gate | Все user API-вызовы сериализованы через общий асинхронный gate; очередь, FLOOD_WAIT/timeout и безопасный статус. Bot позже должен использовать тот же gate. | **Реализовано для user.** [TelegramApiGate](../McpHost.Core/Telegram/TelegramApiGate.cs), [ADR 0013](adr/0013-p2b-telegram-api-gate.md). Требование общего gate для будущего bot остаётся. |
| Telegram user read | `get_me`, `get_connection_status`, `list_dialogs`, `get_history`, `get_message`, поиск внутри peer; ограничение страниц/cursor, без скачивания медиа и mark-read. | **Реализовано с fake-тестами.** [TelegramUserModule](../McpHost.Core/Modules/TelegramUserModule.cs), [TelegramTests](../Tests/McpHost.Tests/TelegramTests.cs). Live smoke и полный протокол фазы 2 отсутствуют. |
| Read allowlist | Пустой список запрещает чтение peer; точное совпадение `peer_type + peer_id`, UI галочек, проверка каждого read tool и применение изменений после Save. | **Реализовано с fake-тестами.** [модель](../McpHost.Core/Settings/TelegramReadAllowlist.cs), [модуль](../McpHost.Core/Modules/TelegramUserModule.cs), [окно](../McpHost.Tray/SettingsWindow.xaml.cs), [ADR 0018](adr/0018-p2g-read-allowlist.md). |
| Telegram user write | `telegram_user_send_message`, write flag/scope/allowlist, audit intent, idempotency не менее 24 ч, `OUTCOME_UNKNOWN` при неопределённом исходе. | **Не реализовано.** В settings есть write flag и peer list, но send tool, журнал операций и enforcement отправки отсутствуют. |
| Telegram bot и updates | Независимые bot credentials/tokens и политики; get_me/status/send; один consumer на token; on-demand updates/cache 24 ч без фонового long-poll host. | **Не реализовано.** Bot в `/status` — заглушка; Telegram.Bot и P2-H/I отсутствуют. Решение об on-demand cache закреплено в [плане фазы 2](PLAN-phase2.md). |
| Hermes и Grok | Допуск sender/chat, дедупликация updates, очередь заданий Hermes; локальный маршрут Grok без внешнего MCP listener, отдельная политика данных. | **Не реализовано.** Совместимость реальных Hermes/Grok/Bionic с MCP также не проверена. |
| Office bridge / Excel / Outlook | net48 IPC bridge с handshake/ACL/версиями, затем ограниченное чтение открытых книг и Outlook; запись отдельно. | **Не реализовано.** `bridge` в status — `not_installed`; Office flag — только задел. |
| Playwright | После утверждения tools/политики: разрешённые URL, отдельный browser profile, timeout/cancel; write/download/upload отдельно. | **Не реализовано.** Есть только disabled flag. |

## 4. Приёмка по фазам

### Фаза 1 — инфраструктура

По [протоколу 27 сентября](acceptance/phase1-protocol.md): **10 PASS, 2 PARTIAL, 0 FAIL** из AC-1.1–AC-1.12. PASS: **AC-1.1–1.6, 1.8–1.10, 1.12**. **AC-1.7** (видимый tray/оконный Start/Stop/status) и **AC-1.11** (поставка с интерактивным запуском) остаются **PARTIAL**. Все три пункта оконного дополнения — настройки/сессии, JSON runner, управление из окна — также **PARTIAL** до демонстрации оператором. Успешные headless-тесты и запуск host/shim на пустой конфигурации не закрывают эти пункты.

### Фаза 2 — Telegram

| Критерий [ТЗ §12.3](TZ-McpHost.md#123-фаза-2--telegram) | Статус на этом срезе |
| --- | --- |
| AC-2.1 — локальный login и restore | **Частично:** код и синтетические тесты есть; live OTP/2FA, restore и отзыв на реальном аккаунте не проверены. |
| AC-2.2 — get_me/dialogs/history/search с пагинацией | **Частично:** tools и fake-тесты есть; обязательный live smoke из плана не зафиксирован. |
| AC-2.3 — доступ аккаунта и read allowlist | **Частично:** fail-closed enforcement и fake-тесты есть; live-проверка границы доступа не зафиксирована. |
| AC-2.4 — user send и права; AC-2.5 — idempotency; AC-2.6 — OUTCOME_UNKNOWN | **Не реализовано:** user send отсутствует. |
| AC-2.7 — FLOOD_WAIT, timeout, отзыв без падения host | **Частично:** безопасные outcomes/status и fake-тесты есть; live-проверки нет. |
| AC-2.8 — независимость bot/user; AC-2.9 — Hermes; AC-2.10 — consumer ownership; AC-2.11 — Grok | **Не реализовано:** bot, updates/cache и адаптеры отсутствуют. |
| AC-2.12 — запрет send без аудита и отсутствие утечек | **Частично:** read-path sanitizer/тесты есть; send-path отсутствует. |

Рабочие блоки **P2-A…P2-G** реализованы в коде и отмечены в [плане](PLAN-phase2.md). **P2-H, P2-I, user send, Hermes и Grok** открыты. Ни один AC-2.x не объявлен полностью принятым: отдельного протокола всей фазы 2 и live-демонстрации нет.

### Фазы 3–5

**AC-3.1–3.6, AC-4.1–4.7 и AC-5.1–5.5 не реализованы и не приняты.** Статусы/flags-заглушки не заменяют IPC bridge, Office или браузерные операции. Перед началом Office нужно зафиксировать IPC ADR и проверить версии/разрядность Office; перед Playwright — согласовать tools, lifecycle, allowlist и побочные действия.

## 5. Эксплуатационные требования

- **Установка:** .NET 10 x64 runtimes `Microsoft.NETCore.App`, `Microsoft.AspNetCore.App`, `Microsoft.WindowsDesktop.App`; unpackaged tray с `host/` и `shim/`. Процедура и контроль SHA-256 — в [INSTALL](ops/INSTALL.md); версии прежней проверки — в [VERSION-MATRIX](ops/VERSION-MATRIX.md).
- **Ключи:** отдельно application/client и operator; shim использует SharedApplication key. Создание, отзыв и восстановление — в [KEYS-DPAPI](ops/KEYS-DPAPI.md). Секреты не передаются в CLI, env, MCP arguments или примеры.
- **Управление:** Start/Stop/Restart, тайм-аут graceful stop 15 секунд, раздельные liveness/readiness и состояния модулей; [START-STOP-STATUS](ops/START-STOP-STATUS.md).
- **Telegram login:** защищённое локальное окно, опциональный restore, локальный logout; [TELEGRAM-LOGIN](ops/TELEGRAM-LOGIN.md). Его текст описывает ранний P2-A и устарел в фразе об отсутствии MCP Telegram tools: сейчас user read tools существуют.
- **Диагностика и обновление:** очищенные файлы audit/diagnostics, экспорт без payload; [DIAGNOSTICS](ops/DIAGNOSTICS.md), [UPDATE-ROLLBACK](ops/UPDATE-ROLLBACK.md). Безопасный исходный шаблон — [settings.template.json](settings.template.json); каталог demo-tool — [demo-read.md](tools/demo-read.md). Отдельный опубликованный каталог схем Telegram tools пока не найден.

## 6. Конкретные следующие результаты

1. Разобрать сбой текущей ACL-проверки в целевой Windows-среде и повторить полный тестовый прогон; отдельно проверить DPAPI CurrentUser под профилем оператора. Не принимать защиту файлов по прежнему протоколу при текущем красном тесте.
2. Выполнить и записать интерактивную демонстрацию фазы 1 по [DEMO-WINDOW](ops/DEMO-WINDOW.md), закрыв либо оставив открытыми AC-1.7/1.11 и три пункта оконного дополнения по факту.
3. Проверить Telegram user-read на тестовом аккаунте: login/restore/revoke, диалоги, историю, поиск, pagination и read allowlist; записать протокол AC-2.1/2.2/2.3/2.7/2.12. Отдельно проверить передачу владения `session.lock` между tray и host: [ADR 0014](adr/0014-p2c-telegram-user-module.md) описывает возможный отказ host restore, пока tray держит сессию.
4. Реализовать P2-H on-demand updates/cache с TTL 24 ч и единственным consumer, затем P2-I bot credentials/status/send с отдельными tokens и политиками. После этого — user send с idempotency/audit/uncertain outcome, очередь Hermes и локальный адаптер Grok; зафиксировать полную приёмку AC-2.4–2.12.
5. Только после закрытия Telegram перейти к Office bridge, Excel/Outlook и Playwright согласно фазам 3–5. Для внешних клиентов записать реальные версии и результаты interoperability; прежняя [матрица](ops/VERSION-MATRIX.md) подтверждает лишь локальные harness/shim/runner.

## 7. Фактическая проверка этого среза и ограничения

Команда `dotnet build McpHost.slnx -c Release --no-restore` прошла для всего solution: **0 warnings, 0 errors**. Команда `dotnet test McpHost.slnx -c Release --no-restore` в той же рабочей копии дала **248 passed, 1 failed, 2 skipped, всего 251**. Сбой: `TelegramTests.Files_and_directory_are_owned_by_current_user_with_no_inherited_access`, утверждение `directoryAcl.AreAccessRulesProtected` в [TelegramTests.cs](../Tests/McpHost.Tests/TelegramTests.cs). Пропущены проверки DPAPI CurrentUser для settings и Telegram, поскольку API недоступен в этом контексте. Причина ACL-сбоя этим документированием не установлена: нужна проверка на целевой файловой системе/под профилем оператора или исправление реализации/тестовой предпосылки по результату диагностики. Прежние [200/200](acceptance/evidence/2026-09-27-release.md) для фазы 1 и [218/218](acceptance/evidence/2026-09-27-p2a.md) для раннего P2-A относятся к другим запускам и не перекрывают нынешний результат.

Это снимок **незакоммиченной рабочей копии**: в `git status` уже присутствовали удаления старых UI-проектов и служебные неотслеживаемые файлы. Они не интерпретировались как результат этой задачи. Реальный Telegram аккаунт, внешние MCP-клиенты, интерактивный tray и опубликованный архив фазы 2 этим срезом не проверялись.
