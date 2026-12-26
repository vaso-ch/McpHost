# McpHost documentation

- [Install and first run](ops/INSTALL.md)
- [Telegram local login (P2-A)](ops/TELEGRAM-LOGIN.md) · [Session/login ADR](adr/0012-p2a-telegram-session-login.md)
- [Keys and DPAPI](ops/KEYS-DPAPI.md) · [Start/Stop/Status](ops/START-STOP-STATUS.md)
- [Update/rollback](ops/UPDATE-ROLLBACK.md) · [Diagnostics](ops/DIAGNOSTICS.md)
- [Window demonstration](ops/DEMO-WINDOW.md) · [Version matrix](ops/VERSION-MATRIX.md)
- [Phase-1 acceptance and remaining checks](acceptance/phase1-protocol.md)
- [Demo tool, schema and HTTP/stdio examples](tools/demo-read.md)
- [Publish script](../scripts/publish-unpackaged.ps1) · [Package verification](../scripts/test-unpackaged.ps1)
- [Technical specification](TZ-McpHost.md) · [Phase-1 plan](PLAN-phase1.md) · [Phase-2 plan](PLAN-phase2.md) · [Ship decision](adr/0011-p1k-unpackaged-ship.md)

Phase 1 ships an unpackaged .NET 10 FDD win-x64 directory/ZIP. Runtime state stays outside the package. Scripts require the source checkout and SDK; installed operators normally launch McpHost.Tray.exe. MSIX and Office/Playwright modules are not part of Phase-1 delivery. Telegram Phase-2 plan: [PLAN-phase2.md](PLAN-phase2.md).
