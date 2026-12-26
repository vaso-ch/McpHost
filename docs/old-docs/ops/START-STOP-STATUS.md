# Start, Stop and status

The main window and tray menu share Start, Stop and Restart. Start finds host/McpHost.exe relative to the tray, launches without a persistent console, and waits for authenticated readiness. It does not select another port. An occupied port, existing configuration owner, missing settings or missing application key produces a fixed message.

Stop calls POST /admin/stop with the local operator key and waits for shutdown. Application keys cannot stop the host. Restart requires a successful Stop before a new Start. Shutdown waits for admitted work for up to fifteen seconds; the tray allows additional transport/exit time. Timeout does not prove rollback of an external operation.

Closing the main window hides it. Exit tray quits the UI and leaves the host running. Stop host and Exit tray are separate actions. Closing the MCP Runner cancels its local request/session and does not stop the host.

Status is polled every two seconds while the main window is visible and ten seconds when hidden. The window shows configured/active port, host state, liveness, readiness, PID, uptime and separate demo, telegram_user, telegram_bot and bridge states. Disabled/not_installed stubs are expected. A saved port change requires Restart; the current tray remembers the active old port. A newly opened tray cannot scan for an old endpoint after settings changed in another session.

GET /status accepts an active application or operator Bearer from settings. Its JSON contains host, port, modules, liveness, readiness, additive metrics and diagnostics.audit_available. Module availability is independent of host readiness. Metrics include calls, failures by safe code, durations, queue depth, active calls and last success. No unauthenticated health endpoint exists.

## Operator-managed startup (opt-in)

The application does not register autostart. If desired, the operator can open shell:startup in Windows Explorer and place a shortcut to the chosen version's McpHost.Tray.exe there. That launches the tray UI after sign-in; it does not automatically press Start or launch the host. Do not place credentials in shortcut arguments. Remove/update the shortcut when disabling startup or changing versions.
