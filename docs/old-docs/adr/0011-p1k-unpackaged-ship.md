# ADR 0011: Phase-1 unpackaged FDD delivery

Date: 2026-09-27 (Europe/Moscow). Status: accepted delivery design; desktop acceptance and publisher execution remain open as documented below.

## Decision

Use framework-dependent (FDD) Release win-x64 on .NET 10. Operators install Microsoft.NETCore.App, Microsoft.AspNetCore.App and Microsoft.WindowsDesktop.App 10.x x64. Host already uses ASP.NET Core and tray uses Windows Desktop. This keeps the archive smaller and matches AC-1.11's .NET 10 deployment requirement. Self-contained delivery can be a future profile; it is not required for Phase 1. Direct FDD publish succeeded, so no fallback is justified.

The layout is McpHost.Tray.exe and its publish dependencies at the root, host/McpHost.exe plus dependencies, and shim/McpHost.StdioShim.exe plus dependencies. This matches HostProcessRunner's host/ discovery contract in [ADR 0008](0008-p1h-tray-start-stop-status.md). Core stays UI-free.

## Reproduction and contents

From the repository root, run powershell -File scripts/publish-unpackaged.ps1. Optional -RestoreSource points to an available NuGet source/cache, and -PackageName selects a fresh output name. SDK 10.0.401 is required. Outputs stay in gitignored artifacts/unpackaged; scratch build outputs and copied lock files stay in .build. Existing output names are refused instead of overwritten or deleted.

The script publishes all three projects with explicit TFM, RID, Release and SelfContained=false. A temporary props file imports the repository's Directory.Build.props and redirects each project's lock file to its own scratch copy. RID restore therefore preserves the repository lock files. A metadata failure from dotnet --info warns; SDK and runtime enumeration are checked separately. Publish/validation failures stop archive creation.

The archive contains only publish outputs, selected docs (README, safe template, TZ, PLAN, ops, tools, acceptance, ADRs), the publish/check scripts and a SHA-256 manifest. The ZIP receives a separate SHA-256 sidecar. No LocalAppData traversal or copying occurs. Live settings, keys, DPAPI blobs, sessions, logs, audit, private exports and user profiles are excluded. The template has an empty keys array and disabled module/write flags. No MSIX, service, Telegram phase-2, Office or Playwright integration is shipped.

The headless checker verifies required files, .NET 10 shared-framework references, win-x64 dependency targets and PE apphosts, template defaults, file allowlists, manifest hashes and ZIP content equivalence. It rejects state files and MSIX artifacts.

## Verification and remaining gaps

Release build: 0 warnings/errors. Codex-environment tests: 199 passed, 1 skipped. Operator host-shell re-run: 200 passed, 0 skipped. Direct FDD publishes: all three successful. Published Host/Shim apphosts load the runtime and reject missing keys safely. OS socket evidence is now emitted by GatewayTests; no wildcard/LAN/IPv6 listener exists for its tested port.

During Codex execution, powershell -File was blocked by the session's script execution policy. Operator host-shell follow-up the same day verified scripts/publish-unpackaged.ps1 end-to-end with process-scoped -ExecutionPolicy Bypass (no machine policy change, no WDAC bypass) and produced a valid FDD archive. Interactive NotifyIcon/window acceptance still requires the operator desktop. The optional runner UI harness was previously blocked by Windows Application Control; interactive NotifyIcon/window acceptance still requires the operator's normal desktop session. DPAPI CurrentUser's direct probe remains skipped here.

[Acceptance protocol](../acceptance/phase1-protocol.md) records ten AC passes and two partial results, with manual window steps. [Version matrix](../ops/VERSION-MATRIX.md) and [cleaned evidence](../acceptance/evidence/2026-09-27-release.md) record exact versions and limits. Full desktop Phase-1 acceptance is not declared complete.
