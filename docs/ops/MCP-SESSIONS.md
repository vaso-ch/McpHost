# MCP sessions

Initialize one MCP session for a batch of tool calls and send its `Mcp-Session-Id` on subsequent requests. Close it with `HTTP DELETE /mcp` using the same session header when the batch is finished.

The host allows at most 128 concurrent sessions. A new initialize request beyond this limit returns HTTP 429 with `{"reason":"session_limit"}` and records a `SessionLimit` diagnostic without the API key. Reuse or close sessions; the limit is not increased automatically.
