# Update and rollback

## Update

1. Finish or cancel active runner/client calls. Use Stop and wait for stopped. Exit tray separately; closing the main window only hides it.
2. Keep the previous archive and install directory. Verify the new archive hash and extract it to a new versioned directory. Do not extract over a running installation.
3. Preserve LocalAppData/McpHost, or the configured external settings root. The publish script never copies it. Settings, DPAPI material and protected diagnostic/audit files remain with the Windows user.
4. Launch the new tray, check profiles/port, Start, inspect independent module states, and run demo.list_items with {"limit":2}. Update an operator-managed startup shortcut to the new tray path only after this succeeds.
5. Keep the previous binaries until the operator accepts the update. Do not remove another process merely because it owns the configured port.

## Rollback

Stop the new host, Exit tray, and launch the previous complete directory or re-extract its verified archive. Keep the same external user-state directory. Check its schema compatibility before rolling back across a future settings-schema change; this Phase-1 package uses version 1 and does not implement migrations or a rollback installer. Restore the prior startup shortcut if one was configured.

There is no automatic updater, credential migration, service installation or rollback script. Do not put live settings or secret backups in a release ZIP. DPAPI recovery and a settings reset are described in [KEYS-DPAPI](KEYS-DPAPI.md).
