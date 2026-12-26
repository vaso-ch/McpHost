# Keys and optional DPAPI

Keys live only in application settings. The UI masks keys and does not provide reveal/copy/export. Generated keys work with the runner and shared-settings shim without printing their values.

1. Open Settings / Keys & scopes while the host is stopped.
2. Add a Client profile with a short client ID and demo:read scope. Use Generate (leave import blank) or the masked import field for a credential already known to a separately configured client. Never paste it into MCP JSON, a terminal command, a URL, documentation or diagnostics.
3. Add the separate local Operator key. It authorizes administration, not MCP tools. Save before the first Start; an operator key created later is not automatically recognized by a running host that has never loaded it.
4. For stdio, add a SharedApplication key with demo:read. The shim deliberately does not fall back to Client or Operator keys.
5. Enable Demo, optionally select DPAPI CurrentUser protection, then Save. Keys/scopes and revocation are staged until Save. A running host reload requires its currently accepted operator credential; the UI reports whether live apply succeeded.

Rotation/revocation changes the saved credentials. Reconnect runner and external MCP sessions afterwards. Client profiles cannot receive host administration scopes. Plaintext mode still uses current-user ACLs; optional DPAPI additionally ties encrypted material to the Windows user/profile. No environment variable, external vault or CLI secret is supported.

## DPAPI loss or corrupt settings

The UI refuses to overwrite an undecryptable/invalid settings file. To start fresh: stop this user's host if it is still running, Exit tray, and move the affected settings.json to a private recovery location outside the installation/repository. Relaunch the tray with the same store path; a missing settings.json creates empty defaults. Generate fresh application and operator keys, restore non-secret preferences and Save. Existing clients must be configured again. If administration is no longer possible, end the affected user's host/session through the operator's normal Windows process/session controls; do not stop an unrelated port owner.

Do not attempt to make copied DPAPI ciphertext readable under a different account. Retaining a private encrypted recovery copy may help only if the original profile can be restored. The application's recovery path is reconfiguration, not a decryption bypass. Actual CurrentUser round-trip verification is pending under the operator profile; see [acceptance](../acceptance/phase1-protocol.md).
