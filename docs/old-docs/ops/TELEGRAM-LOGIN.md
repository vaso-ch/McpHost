# Telegram local session (P2-A)

1. Start the unpackaged tray app. Open **Settings → Sessions → Open Telegram session**, or **Telegram session** from the tray menu.
2. Enter your Telegram application api_id, api_hash and international phone number in the masked fields. Check **Restore this session when the tray starts** if wanted. Click **Save credentials**. This saves independently of the main MCP settings and clears any prior local Telegram session.
3. Click **Login / reconnect**. Enter the verification code and, if requested, the two-step verification password in the local masked dialog. Each attempt has a three-minute limit. Cancel either in the prompt or session window. The status becomes **connected** after authentication and current-user verification succeed.
4. With startup restore selected, restart the tray to reuse the protected session without entering OTP again. If authorization was revoked, status becomes **needs_auth**. Login remains an explicit operator action.
5. **Logout locally** disconnects Telegram and deletes local session material. It retains app credentials and does not revoke the remote authorization. Use Telegram's Devices settings for that action.

Data lives in `%LOCALAPPDATA%/McpHost/Telegram`: settings.dpapi and session.dpapi, protected with DPAPI CurrentUser and the current user's ACL. The host's optional config-path override does not move this store. Never copy these files into the repository or diagnostics bundles. If the Windows profile cannot decrypt them, use Logout locally and save credentials again. A StorageUnavailable error can also mean another tray instance holds the session; close that instance before retrying.

This session is owned by the tray in P2-A. Closing its window keeps an authenticated connection; exiting the tray disconnects it. The HTTP host continues to report Telegram tools as unavailable. No Telegram MCP tools, bot integration or chat access are included yet.

## Manual acceptance with an operator account

- Save credentials; verify successful OTP and 2FA login and connected status.
- Restart with restore selected; verify no OTP dialog.
- Revoke this authorization from Telegram's Devices settings; reconnect and verify needs_auth without automatic login.
- Cancel a prompt and close the session window during login; verify the attempt ends.
- Logout; verify session.dpapi is gone and the next login requires authentication.
- Confirm no credentials, OTP/password or session bytes appear in application diagnostics.

These live checks are not claimed by the synthetic automated tests. See [ADR 0012](../adr/0012-p2a-telegram-session-login.md).
