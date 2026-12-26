<!-- task-editor
version: 3
-->

# Project

<!-- document-meta
{"collapsed_sections":[],"dispatches":[],"document_id":"00000000-0000-4000-8000-000000000138","imports":[],"project_instructions":"","section_codes":{},"spec_proposals":[]}
-->

<!-- section:id=S-00000000-0000-4000-8000-000000000206 intro_length=666 -->
# A. ТЗ MCP-модуля: Telegram bot и локальные потребители
этот модуль работает в рамках системы McpHost, которая описана в ..\McpHost.tasks.md

даёт ИИ системе доступ через MCP к боту в Telegram для выдачи команд 

**Статус:** первая рабочая часть реализована: `Telegram.Bot` 22.10.3, отдельное DPAPI-хранилище токена Hermes, настройка токена и включение модуля в локальном окне, `telegram_bot_get_me` и `telegram_bot_get_status` с `telegram_bot:read`, регистрация модуля в host и реальный lifecycle в `/status`. Bot API updates подключены к внутреннему cache, но публичный tool и надёжная очередь заданий ещё не готовы. Токен Grok и send не подключены. Без настроенного токена сетевой вызов к настоящему боту не проверен.

<!-- requirement:id=R-00000000-0000-4000-8000-000000000158 -->
Bot identity и tools

Bot использует Telegram.Bot и отдельные tokens/политики от user-сессии. Hermes и Grok имеют разные bot tokens; у каждого token ровно один consumer updates. Bot не отдаёт историю пользователя и не использует user credentials. Локальный UI управляет credentials и outbound chat allowlist; credentials не попадают в MCP tools, env или CLI.

Доступные tools: `telegram_bot_get_me`, `telegram_bot_get_status`. В окне настроек на вкладке Sessions токен Hermes сохраняется отдельно от MCP settings и Telegram user session; кнопка **Test bot connection** вызывает `getMe` с таймаутом 15 секунд и показывает ID/username либо безопасную ошибку. На вкладке Policies включается модуль. При сохранении создаётся отдельный клиентский профиль `local-telegram-bot` со scope `telegram_bot:read`, если такого scope ещё нет. Токен зашифрован DPAPI CurrentUser и не выводится после сохранения. При отсутствии токена модуль показывает `needs_auth`.

Запланированы `telegram_bot_get_updates` и `telegram_bot_send_message`. Send принимает chat_id, text, optional reply_to, idempotency_key; требуется scope, write flag, outbound allowlist, audit intent и безопасный `OUTCOME_UNKNOWN` после возможной доставки. Bot-сообщения не предоставляют произвольную user-history.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":1265,"code":"A.1","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000202 -->
Updates и cache (P2-H)

Host не ведёт собственного фонового long-poll. Клиентский MCP-вызов запрашивает новые updates из Telegram и возвращает их из защищённого cache; cache хранит данные **24 часа с последнего доступа**, затем очищается. Все Telegram API calls, включая будущий bot, проходят через **общий** `TelegramApiGate`: один активный вызов, остальные асинхронно ждут. Update ID дедуплицируется; offset продвигается только после надёжного сохранения принятого задания там, где существует очередь. Cache не служит второй очередью Hermes и не создаёт второго consumer того же token. Содержимое updates не попадает в diagnostics/metrics labels.

Сейчас [TelegramUpdatesCache](../../McpHost.Core/Telegram/TelegramUpdatesCache.cs) выполняет on-demand refresh через подключённый Telegram.Bot fetcher, сериализует вызовы через общий gate, хранит не более 1000 updates в памяти, дедуплицирует ID и очищается после 24 часов простоя. Подтверждённый offset продвигается только отдельным `AcknowledgeThroughAsync` после принятия update потребителем; чтение само его не меняет. Bot API `Message` приводится к chat ID, sender ID, message ID и text; при `SenderChat` sender ID становится `null`, чтобы анонимный администратор не проходил проверку по фиктивному `From`. Публичного MCP tool и устойчивой очереди заданий пока нет. Тесты проверяют offset, пагинацию, expiry, общий gate и безопасный исход ошибки. Семантика подтверждения offset описана в [Telegram Bot API](https://core.telegram.org/bots/api#getupdates).
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":1508,"code":"A.2","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000163 -->
Hermes и Grok

Hermes допускает задание только после проверки sender ID и chat ID; в группе анонимный неподтверждённый отправитель отклоняется. Дубликат update не запускает повторную задачу. У задания стабильный job_id и состояния accepted/running/succeeded/failed/cancelled. Ответ не раскрывает secrets, config или stack trace. Hermes может требовать локальный адаптер, если его фактический клиент говорит OpenAI HTTP, а не MCP.

Grok использует отдельный локальный маршрут и scope без внешнего MCP listener. Передачу полного содержимого user-чатов вовне выключить по умолчанию; источники, адресат, объём и инициатор передачи требуют отдельного решения. Совместимость реального Grok Bot ещё не доказана.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":704,"code":"A.3","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000230 -->
Приёмка

Порядок: P2-H cache/ownership → P2-I bot credentials/status/send → Hermes job queue и Grok adapter. Credentials и identity/status готовы; AC-2.8–2.11 и bot/send часть AC-2.12 сейчас открыты. Тесты проверяют зашифрованную запись и вызов модуля через подставную Bot API connection. Проверить живой `get_me` с токеном, единственного consumer на token, expiry/cache dedup, авторизацию sender/chat, запрет отправки за пределы allowlist, idempotency и отказ аудита. Текущее архитектурное решение сохранено в [старом плане фазы 2](../old-docs/PLAN-phase2.md).
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":561,"code":"A.4","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- /section -->
<!-- section:id=S-00000000-0000-4000-8000-000000000291 intro_length=0 -->
# 2. Основные команды MCP
<!-- requirement:id=R-00000000-0000-4000-8000-000000000153 -->
Команды

| Команда | Назначение | Основные аргументы |
| --- | --- | --- |
| `telegram_inbox_list` | Получить навигируемый список необработанных или назначенных агенту событий | `agent`, `status`, `cursor`, `limit`, `waitSeconds` |
| `telegram_event_get` | Получить полное сообщение, callback или событие | `eventId` |
| `telegram_event_ack` | Отметить событие обработанным, ошибочным либо отложенным | `eventId`, `status`, `error` |
| `telegram_chats_list` | Получить список известных чатов | `query`, `cursor`, `limit` |
| `telegram_messages_list` | Получить локально сохранённые сообщения чата | `chatId`, `threadId`, `before`, `after`, `cursor`, `limit` |
| `telegram_send_message` | Отправить ответ пользователю | `chatId`, `text`, `threadId`, `replyToMessageId`, `parseMode`, `idempotencyKey` |
| `telegram_edit_message` | Изменить ранее отправленное ботом сообщение | `chatId`, `messageId`, `text`, `parseMode` |
| `telegram_delete_message` | Удалить сообщение с проверкой разрешений | `chatId`, `messageId` |
| `telegram_send_media` | Отправить документ, изображение, аудио или видео | `chatId`, `file`, `caption`, `replyToMessageId`, `idempotencyKey` |
| `telegram_file_get` | Скачать вложение входящего сообщения во временное хранилище | `fileId`, `eventId` |
| `telegram_answer_callback` | Ответить на нажатие inline-кнопки Telegram | `callbackQueryId`, `text`, `showAlert` |
| `telegram_set_activity` | Показать `typing`, `upload_document` и другое состояние | `chatId`, `action` |
| `telegram_route_get` | Получить текущего агента и его сессию для чата | `chatId`, `threadId` |
| `telegram_route_set` | Выбрать агента для дальнейших сообщений | `chatId`, `threadId`, `agent` |

Все команды записи должны принимать `idempotencyKey` или внутренний `correlationId`.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":1775,"code":"2.1","collapsed":false}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000148 -->
Входящие сообщения

Telegram Gateway должен:

1. Получить Update через webhook.
2. Проверить секрет webhook и допустимого пользователя/чат.
3. Сохранить исходное событие в локальной базе.
4. Устранить дубликаты по `update_id`.
5. Определить агента по маршруту чата.
6. Создать агентное задание.
7. Передать ответ агента в `telegram_send_message`.
8. Зафиксировать связь:

```
Telegram update
→ агентная задача
→ вызовы MCP
→ Telegram-ответ
```

В событии сохранять:

- `eventId`;
- `updateId`;
- `chatId`;
- `threadId`;
- `messageId`;
- отправителя;
- текст и ссылки на вложения;
- `agent`;
- `sessionId`;
- статус обработки;
- количество попыток;
- время получения.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":666,"code":"2.2","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000108 -->
Callback и уведомления

Не называть отправку события из MCP «callback в агента».

Правильная схема:

- Telegram webhook → Telegram Gateway;
- Telegram Gateway → Hermes A2A/API;
- Telegram Gateway → xAI Responses API;
- либо Telegram Gateway → очередь → Grok Bot routine.

Предусмотреть интерфейс `IAgentTriggerAdapter`:

```
TriggerAsync(agent, sessionId, eventId)
```

Реализации:

- `HermesA2ATriggerAdapter`;
- `HermesApiTriggerAdapter`;
- `XaiResponsesTriggerAdapter`;
- `GrokBotPollingAdapter`;
- будущий `GrokBotTriggerAdapter`, если xAI выпустит официальный входной API.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":577,"code":"2.3","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000111 -->
Хранение и ограничения

- В памяти держать только активные события и последние сообщения.
- Историю и очереди хранить в SQLite или существующем хранилище платформы.
- Вложения сохранять во временные файлы с TTL.
- Все списки возвращать постранично через opaque `cursor`.
- Не возвращать бинарные файлы в MCP-ответе без явного запроса.
- Не передавать токен Telegram агентам.
- Ограничивать допустимые `user_id`, `chat_id` и размер файлов.
- Для удаления, массовой рассылки и отправки во внешний чат требовать подтверждение.
- Вести аудит: кто инициировал действие, какой агент его выполнил и какое Telegram-сообщение было создано
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":629,"code":"2.4","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- requirement:id=R-00000000-0000-4000-8000-000000000182 -->
Критерии готовности

- Одно входящее сообщение создаёт не более одной агентной задачи.
- Hermes получает Telegram-сообщение автоматически и отвечает в тот же чат.
- Переключение `/hermes` и `/grok` не смешивает контексты.
- Grok Bot может прочитать очередь через Custom MCP и отправить ответ.
- Отдельно документировано, что realtime Grok требует xAI API либо будущего trigger API Grok Bot.
- После перезапуска не теряются необработанные события и связи с агентными сессиями.
<!-- requirement-meta
{"after_length":0,"auto_numbered":true,"body_length":475,"code":"2.5","collapsed":false,"first_paragraph_heading":true}
-->
<!-- /requirement -->
<!-- /section -->
