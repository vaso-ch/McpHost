# Operator window demonstration

Run these steps under the intended Windows operator profile after installing the archive. No fake screenshots or unattended GUI success is recorded. The P1-I offscreen harness was blocked by Windows Application Control; complete this desktop check only through the normal approved application launch.

## 1. Settings and sessions

1. Launch the tray. Open Settings from both the main window and tray menu.
2. Review Endpoint, Keys & scopes, Policies, Limits, Protection and Sessions. Verify secrets stay masked and the future integration/login fields remain disabled.
3. Create application/client and operator keys; add a SharedApplication key if using the shim. Grant demo:read, enable Demo, Save.
4. Start the host and connect MCP Runner. Refresh Sessions; confirm a client/state/connected-time row and no token or transport session ID.
5. Disconnect runner and refresh sessions. Revoke a test client key, Save and confirm that it can no longer reconnect.

Automated support: SettingsEditorTests.Offline_setup_stages_keys_masks_all_views_and_separates_roles and Running_host_safe_sessions_reload_and_revoke_work_across_settings_services. Prior P1-G offscreen checks covered layout/masking; they are not this interactive acceptance pass.

## 2. Interactive JSON runner

Open MCP Runner from the window and tray menu. Select an application profile (no Operator entry), Connect, choose demo.list_items, and execute {"limit":2}. Confirm formatted JSON with two items, correlation_id and elapsed time. Enter malformed JSON and confirm local feedback without a request. During a pending operation, Cancel should report interruption and require reconnect; fast demo calls may finish before a click. Close the runner and confirm the host remains ready.

Automated support: McpRunnerTests.Real_gateway_demo_list_call_policy_errors_and_revocation, Invalid_arguments_are_rejected_locally_without_http, Cancel_interrupts_http_and_requires_explicit_reconnect, and the JSON/SSE header/format tests. Synthetic long-running requests, cancellation and diagnostics are tested headlessly; no production delay tool is added just for a GUI demonstration.

## 3. Window and tray Start/Stop

Stop the host, Start again, and observe starting then ready. Confirm duplicate Start is disabled and port/PID/module indicators update. Close the main window: the tray remains and host stays ready. Reopen it and Restart. Stop must end the host, while Exit tray must leave a separately running host alive. Reopen the tray and stop that host using the operator API. Check a port conflict only with a process the operator controls; do not terminate an unknown owner.

Automated support: HostControlTests.Real_process_starts_restarts_and_survives_tray_disposal_until_explicit_stop, Already_ready_and_duplicate_start_never_spawn_a_second_host, HostManagementTests.Second_process_fails_single_instance_and_first_stops_cleanly_then_restarts and Occupied_port_process_fails_without_killing_listener_or_retaining_mutex.

Record actual desktop observations, versions and date in [phase1-protocol](../acceptance/phase1-protocol.md). Until then its window rows and AC-1.7/AC-1.11 remain partial.
