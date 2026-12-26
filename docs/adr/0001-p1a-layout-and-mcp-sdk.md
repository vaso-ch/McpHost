# ADR 0001: P1-A layout, WPF shell and MCP SDK

Date: 2026-09-27. Status: architecture selected; restore, build, SDK smoke tests and host/shim stubs PASS per operator verification; interactive tray smoke pending.

## Decision

Use .NET SDK 10.0.401, pinned by global.json with roll-forward disabled. Host, Core, Contracts, StdioShim and Tests target net10.0; Tray targets net10.0-windows. Core references only Contracts. Contracts remains an empty library foundation until module contracts are implemented in P1-C; no speculative module API is introduced here.

McpHost.slnx contains these six projects only. McpHostConsoleUi and McpHostUi are retired, preserved outside the solution. Neither their net8 target nor EnableMsixTooling participates in the new build. No packaging/deployment project is required.

Use WPF for the initial unpackaged tray shell. A framework-provided Windows Forms NotifyIcon supplies the notification-area icon and Open/Exit menu; the window remains WPF. Closing hides the window; Exit disposes the icon and ends the tray process. This is a temporary UI baseline that may remain if adequate. Unpackaged WinUI requires a later ADR and must retain a separate host without MSIX. Start/Stop, settings, session management and JSON runner are later chunks.

Pin ModelContextProtocol.AspNetCore 2.2.0 in Host and ModelContextProtocol 2.2.0 in StdioShim. Tests consume these through project references. NuGet.Config selects the official nuget.org feed. Package lock generation is enabled; populated lock files for package-bearing projects can only be finalized after successful restore. Do not treat an empty lock produced by failed restore as validation.

The required protocol remains MCP 2025-11-25, Streamable HTTP with stateful sessions and SSE within that transport. Version 2.2.0 defaults to stateless behavior for the newer protocol; explicitly select HttpServerSessionMode.Stateful. Do not silently adopt the newer protocol, hybrid mode or legacy /sse endpoint. The eventual gateway/client must enforce and test negotiation of the selected revision; choosing a session mode alone is not proof of exact-version negotiation.

Host currently prints a skeleton message and exits without opening a listener. Shim writes its unimplemented diagnostic to stderr, leaves stdout empty and returns exit code 1. This avoids exposing an endpoint before P1-B/P1-D security exists. No settings, credentials, business tools or custom MCP protocol fields are introduced.

## SDK smoke and limits

McpSdkSmokeTests checks SDK initialize deserialization/serialization for 2025-11-25, explicit stateful HTTP options, the Streamable HTTP SSE handler surface, and stdio types/DI registration. It opens no socket or subprocess. This is a package API smoke, not transport interoperability acceptance or completed AC-1.4/AC-1.6. HTTP/shim execution and client isolation remain later chunks.

Test packages: Microsoft.NET.Test.Sdk 17.14.1, xunit 2.9.3, xunit.runner.visualstudio 3.1.4. All projects target .NET 10.

## Verification on this workspace

Operator-reported verification outside the sandbox, recorded 2026-09-27:

- NuGet restore: PASS.
- `dotnet build McpHost.slnx`: PASS, zero warnings and zero errors.
- `dotnet test`: PASS, 3/3 SDK smoke tests.
- Host: PASS, prints the skeleton message and exits with code 0.
- StdioShim: PASS, diagnostic appears only on stderr, stdout remains empty, exit code 1 as expected for the stub.

These results resolve the earlier sandbox restore blocker (NU1301: network access to api.nuget.org:443 denied). They were supplied by the operator and were not rerun in this documentation update. Package versions remain unchanged.

Earlier local checks also confirmed SDK 10.0.401 and .NET/Windows Desktop runtimes 10.0.12, with successful Core, Contracts and WPF Tray builds and zero warnings/errors. The solution requires no Telegram credentials, Office, MSIX or Windows Service.

Tray interactive behavior remains unverified: the operator report does not cover notification-area Open/Exit or window hide/reopen behavior. To check it, run from the repository root:

~~~powershell
dotnet run --project McpHost.Tray --no-build
~~~

Expected: an unpackaged WPF window and tray icon; closing the window hides it, Open restores it, and Exit tray ends the tray process. The passing SDK smoke tests establish the P1-A package API foundation; they do not establish later HTTP/shim interoperability or AC-1.4/AC-1.6 acceptance.

## Sources

- [Project constraints and layout](../TZ-McpHost.md), sections 3–5 and 12.2.
- [P1-A plan](../PLAN-phase1.md).
- [Official SDK package 2.2.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.2.0).
- [Versioned SDK HTTP options](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.2.0/src/ModelContextProtocol.AspNetCore/HttpServerTransportOptions.cs).
- [SDK stateful transport documentation](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.2.0/docs/concepts/stateless/stateless.md).
