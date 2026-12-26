# Diagnostics, audit and support exports

Default paths are LocalAppData/McpHost/diagnostics and LocalAppData/McpHost/audit. A custom settings root uses its protected children; repository-local log paths are refused and fall back to the normal user root when available. Current-user-only ACLs apply. Each channel uses 10 MiB files, at most ten files and fourteen-day retention. Purging happens on append; creation age also limits continuously active low-volume files. Expired files are excluded from export.

Diagnostic records contain UTC time, fixed event code and safe exception category/settings error. Audit records contain UTC time, correlation_id, nullable operation_id, client_id, registered module/tool, outcome, duration_ms and safe_code. They contain no tool payloads, credentials, session material or raw exception dumps. Repeated auth failures are limited to five diagnostic emissions per minute per hub and never record the presented key.

If an audit append fails, Phase-1 reads remain available. A fixed warning and diagnostics.audit_available=false identify the condition. Check free space, the configured directory and current-user access; do not weaken the ACL to Everyone. A successful later append clears the condition.

## Export

There is no export button, HTTP export endpoint or installed export command in this release. A trusted local .NET integration can call SettingsService.Diagnostics.Export(destinationDirectory), using the same loaded SettingsStore. It creates a new protected diagnostics-export.jsonl, projects only allowed metadata and re-scrubs values before writing. Existing output files and repository destinations are refused. Check the returned Boolean; a false result is not a complete export. The helper is documented in [ADR 0010](../adr/0010-p1j-diagnostics-audit-metrics.md).

Do not collect settings.json, raw HTTP/SDK dumps, console transcripts with credentials, session IDs or runner history for support. The runner does not persist request/response history. AC-1.10 automated tests inject synthetic markers and scan diagnostics/audit/export/stderr and shipped documentation; these checks do not authorize collecting real secrets. Package hashes are integrity checks, not signatures or a trust decision.
