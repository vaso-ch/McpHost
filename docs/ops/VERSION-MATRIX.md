# Verified version matrix

Date: **2026-09-27, Europe/Moscow**. P1-K verification, based on P1-J source plus this P1-K working tree.

| Component | Observed version / result |
| --- | --- |
| Windows | Home / Core, display version 25H2, build 26200.9457, x64. Registry ProductName reports Windows 10 Home; build and edition are recorded without inferring another marketing name. |
| SDK | 10.0.401, commit e34a38d2ae; global.json rollForward=disable |
| .NET host | 10.0.12, x64, RID win-x64 |
| Required shared frameworks | Microsoft.NETCore.App, Microsoft.AspNetCore.App, Microsoft.WindowsDesktop.App: all 10.0.12 installed and used for verification; delivery requires x64 10.x |
| MCP packages | ModelContextProtocol 2.2.0; ModelContextProtocol.AspNetCore 2.2.0 |
| Test harness | Microsoft.NET.Test.Sdk 17.14.1, xUnit 2.9.3, VS runner 3.1.4 |
| Delivery | Release, FDD, win-x64; tray root, host/ and shim/; no MSIX |
| Verified clients | .NET HTTP integration harness, real stdio shim processes, Core MCP Runner and HostControl harnesses |
| Unverified clients | Cursor, Hermes, Grok Bot, Bionic and curl were not interoperability-tested |

## Commands and outcomes

- dotnet build McpHost.slnx -c Release --source "$HOME/.nuget/packages" -p:NuGetAudit=false: **PASS, 0 warnings, 0 errors**.
- dotnet test McpHost.slnx -c Release --no-build --no-restore: **199 passed, 1 skipped, 0 failed, 200 total**. The skipped Windows DPAPI CurrentUser probe requires the operator profile; no claim of successful DPAPI verification in this execution context.
- powershell -NoProfile -File scripts/publish-unpackaged.ps1: **BLOCKED before execution**, system script execution policy. No policy or WDAC bypass was used.
- Direct dotnet publish for each of Host, Tray and StdioShim, with Release, win-x64, SelfContained=false and matching net10.0 / net10.0-windows: **PASS**, all exit 0. Restore used the local package cache and scratch copies of existing lock files; repository locks/package versions are unchanged.
- Both checked-in PowerShell files parse without syntax errors. Their end-to-end execution remains **NOT VERIFIED** under the restricted policy. Run them on the operator machine under its approved script policy.
- Independent headless checks of the published directory and ZIP verify framework references, x64 apphosts, required files, manifest/content hashes, disabled template flags and absence of user-state/MSIX/future integration dependencies. See [evidence](../acceptance/evidence/2026-09-27-release.md).
- Published Host and StdioShim apphosts launched on .NET 10 against empty isolated settings directories: expected exit 1, empty stdout and safe missing-key stderr. No credentials were required to reach this controlled startup rejection. This is not a successful interactive tray launch.

The SDK workload-details part of dotnet --info throws TypeInitializationException in this tool environment; --version and --list-runtimes work, and build/publish/test succeed. The publisher reports that diagnostic failure as a warning, then checks runtime enumeration separately.

Archive: artifacts/unpackaged/McpHost-phase1-win-x64-20260927.zip. Its adjacent .zip.sha256 contains the archive hash. This verification archive was assembled from the successful CLI outputs and explicit documentation allowlist using filesystem copy and ZIP APIs, not by executing the blocked PowerShell script. Both directory and archive are gitignored.

Interactive desktop acceptance remains partial. See [protocol](../acceptance/phase1-protocol.md) and [manual demo](DEMO-WINDOW.md).
