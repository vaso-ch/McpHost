# demo.list_items

The only product tool in Phase 1 reads a deterministic in-memory collection of 237 synthetic items. It performs no Telegram, Office, filesystem or external write operation. Enable Demo and grant the selected application/shared key demo:read. Operator keys cannot call it. Demo is off in the template; disabled tools are hidden and a direct call returns MODULE_DISABLED.

## Input schema

~~~json
{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":2147483647},"cursor":{"type":"string"}},"additionalProperties":false}
~~~

Arguments must be an object. Unknown/duplicate properties, nonpositive limits and invalid cursors fail validation. An omitted limit uses runtime.pageSize (default 50). A positive limit is clamped to runtime.maxPageSize (default/maximum 100). Supply the previous next_cursor unchanged for subsequent pages; do not fabricate or interpret it.

## Output schema

~~~json
{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"}},"required":["id","title"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]},"complete":{"type":"boolean"}},"required":["items","next_cursor","complete"],"additionalProperties":false}
~~~

A successful tools/call contains this object in result.structuredContent and a correlation_id in result._meta. Item IDs start demo-0001; titles start Synthetic item 0001. Responses are bounded by runtime.maxMessageBytes (default/maximum 1 MiB); the module may shorten a page to fit. An unfittable response returns RESPONSE_TOO_LARGE. Default deadlines/parallelism/queue limits are 30 seconds / 8 / 100; live policy still applies to every call.

## HTTP wire example (placeholders, not a credential-provisioning command)

Use the runner or another client that loads its profile from application settings. The example deliberately contains no real key. Do not paste a key into a command line, environment variable, tool arguments or history.

~~~http
POST /mcp HTTP/1.1
Host: 127.0.0.1:17841
Authorization: Bearer <application-bearer-from-settings>
Accept: application/json, text/event-stream
Content-Type: application/json
MCP-Protocol-Version: 2025-11-25

{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"synthetic-example","version":"1"}}}
~~~

Capture Mcp-Session-Id privately from initialize and include it, the same Bearer and protocol/Accept headers on subsequent POSTs. Send each body separately, in order, waiting for initialize before the notification/catalog:

~~~json
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"demo.list_items","arguments":{"limit":2}}}
~~~

The notification receives 202. Replies may be JSON or SSE data frames. GET is an optional event stream; DELETE /mcp closes the session. Every request authenticates. Host-down, revoked keys or invalid sessions require explicit reconnect; do not retry an uncertain operation automatically.

## Stdio example

Configure the MCP client to launch the extracted shim/McpHost.StdioShim.exe with no secret arguments. It reads the same app settings and requires an active SharedApplication key with demo:read. For a separate external state directory, the only supported arguments are --config-path and that directory.

The client writes the same four JSON-RPC messages above as separate UTF-8 lines on stdin, waiting for the initialize reply first. It reads JSON-RPC lines from stdout. Session/Bearer headers are inserted by the shim, never stdin. Stderr contains safe diagnostics only. EOF drains briefly and attempts session cleanup. The shim neither starts the host nor replays requests.

The actual HTTP/shim equivalence and two-process isolation evidence is ShimTests.Shim_matches_http_results_preserves_capabilities_and_deletes_on_eof and Two_processes_with_overlapping_ids_have_distinct_sessions_and_responses. Third-party clients are not claimed compatible without a recorded run.
