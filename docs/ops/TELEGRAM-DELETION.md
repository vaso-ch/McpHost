# Telegram message deletion

`telegram_user_delete_message` returns `status: "not_deleted"` when the requested message is already absent. A successful repeat is safe; an authorization or peer-policy failure still returns an error.

`telegram_user_bulk_delete_messages` checks all supplied IDs before sending any delete request. IDs absent from the selected peer go to `not_deleted_message_ids`; existing IDs are deleted in batches of up to 100. The response is `partial` when some IDs are deleted and others are absent, `not_deleted` when all are absent, and `deleted` when every ID is confirmed deleted. An ID found in a different peer rejects the request before deletion, since the basic-chat delete API does not carry a peer argument.

If Telegram rejects a lookup with `MESSAGE_ID_INVALID`, McpHost checks the IDs in that lookup individually before deleting anything. A delete response with `pts_count = 0` also puts the whole batch in `not_deleted_message_ids`. A positive count confirms the batch.

In this synthetic example, if 1001 was already removed, deleting the four IDs 1001 through 1004 by explicit ID gives the following result.

```json
{
  "status": "partial",
  "deleted_message_ids": [1002, 1003, 1004],
  "not_deleted_message_ids": [1001],
  "uncertain_message_ids": [],
  "not_attempted_message_ids": []
}
```

If a dispatched delete batch fails before its outcome can be confirmed, the response is `OUTCOME_UNKNOWN`. For example, the connection may drop while waiting for Telegram's reply. `uncertain_message_ids` contains that batch's IDs. `not_attempted_message_ids` contains later existing IDs for which no delete request was sent. Previously absent IDs remain in `not_deleted_message_ids`, and earlier confirmed IDs remain in `deleted_message_ids`. Check the uncertain IDs again before deciding whether to repeat them.

If the host deadline interrupts the write before a batch receipt is available, the caller can receive the tool error `OUTCOME_UNKNOWN` without ID arrays. In that case recheck all submitted IDs before retrying.
