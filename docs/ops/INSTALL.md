# Install Phase 1

Use the unpackaged FDD win-x64 archive identified in [VERSION-MATRIX](VERSION-MATRIX.md). No MSIX installation, service registration, Telegram credentials or Office installation is needed.

1. Install the x64 .NET 10 runtimes. The required shared-framework IDs are Microsoft.NETCore.App, Microsoft.AspNetCore.App and Microsoft.WindowsDesktop.App, all 10.x. Check with dotnet --list-runtimes. The verified machine has 10.0.12 of all three. A .NET 8 runtime does not satisfy this package. The SDK is needed only to build, not to run the archive.
2. Verify the archive against its adjacent .zip.sha256 using Get-FileHash -Algorithm SHA256. Extract into a new per-user directory, for example a versioned folder beneath LocalAppData/Programs/McpHost. Keep the complete tree together: tray in the root, host/ and shim/ beneath it.
3. Launch McpHost.Tray.exe. A missing-runtime prompt means the matching x64 runtime is absent. If Windows Application Control blocks execution, have the operator resolve the deployment policy; do not bypass it or switch launchers to evade the block.
4. Open Settings. Create an application/client key with demo:read scope and a separate operator key. If using the stdio shim, create a SharedApplication key with demo:read as well. Save these keys before starting the host. See [KEYS-DPAPI](KEYS-DPAPI.md).
5. Enable Demo on Policies, keep future integration/write flags off, and Save settings. Start the host, wait for ready, and open MCP Runner. Select the client profile, Connect, choose demo.list_items and execute {"limit":2}.

The default user-state directory is LocalAppData/McpHost, resolved by Windows. SettingsStore restricts its files to the current user. Logs and audit use protected sibling directories there. Neither the archive nor updates contain that state. The bundled docs/settings.template.json contains no keys and defaults all modules off; it is a reference, not a replacement for an existing live settings file.

Host, tray and shim accept only an optional --config-path settings-directory override. It changes the store location, not the source of secrets. Keep custom state outside the install/repository directory. Do not provide credentials through environment variables, command-line parameters, vaults or MCP arguments.

After installation follow [Start/Stop/Status](START-STOP-STATUS.md). Desktop acceptance still requires the manual checks in [DEMO-WINDOW](DEMO-WINDOW.md).
