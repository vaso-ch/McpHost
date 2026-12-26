# Word

Откройте документ в классическом Word для Windows. В McpHost включите **Модули и запись → Инструменты классического Word**. Для чтения выдайте ключу `word:read`.

## Навигация

| Задача | Инструменты |
| --- | --- |
| Выбрать открытый документ и изучить его структуру | `word_list_documents`, `word_document_map`, `word_get_outline` |
| Прочитать раздел или фрагмент по привязке к тексту | `word_get_block`, `word_get_range` |
| Изучить таблицы, комментарии и исправления | `word_list_tables`, `word_get_table`, `word_list_comments`, `word_list_revisions` |
| Найти текст и перейти к отдельным совпадениям | `word_search`, `word_result_list_page`, `word_result_list_item` |

Списки результатов поиска сохраняются на диске и привязаны к клиенту. Их можно перечислить через `word_result_lists`, обновить через `word_result_list_refresh` и закрыть через `word_result_list_close`.

## Правка текста

Для правки нужны `word:write` и общее разрешение записи. Начните с копии документа.

1. Передайте `documentId` и текущую ревизию `expectedRevision` в `word_edit_begin`.
2. Используйте полученный `editId` и привязку `anchor` из результата чтения. Для замены через `word_edit_replace` нужен также `expectedTextHash`. Для вставки через `word_edit_insert` укажите позицию `before` или `after`.
3. Проверьте текст и контекст в `word_edit_preview`. Команда `word_edit_rollback` отменяет ещё не применённые операции.
4. Для применения вызовите `word_edit_commit` с `editId` и `confirmationToken` из предпросмотра. Если текст изменился, получите новую привязку и повторите проверку.
