# Project LightWatch

**App-scoped Overwatch 2 datacenter controller, passive ETW match tracker, and squad sync utility for Windows 11 (x64).**

> **Player Safety First:** LightWatch never reads game memory, never modifies game files, never injects into `Overwatch.exe`, and never uses packet-interception drivers (WinDivert/Npcap). All routing uses native Windows Filtering Platform (WFP) rules and passive OS-level ETW network telemetry.

## Features

- **3-State Instant Server Control:** Click any datacenter to mark **Preferred** (Smart Force), **Blocked**, or **Default** — zero Apply button, sub-5ms Panic Reset (`RCtrl + RAlt + Left`).
- **Live Official Cloud Feeds + Relay Containment:** Automatically merges official Google Cloud (`cloud.json`) and AWS (`ip-ranges.json`) prefixes, blocks cross-region Blizzard `AS57976` edge relays (`137.221.64.0/18`) on UDP game ports, and exempts Battle.net login endpoints at weight 15.
- **Natural Earth Holographic Map & Live Console:** Offline 1:110m vector world map plus an optional Phase 1-style Live Engine Console (`Advanced Log Mode`).
- **Zero-FPS-Drop Architecture:** Pins to the last logical CPU thread, enables Windows 11 EcoQoS, enforces a 5% CPU hard cap via Job Objects, and keeps active private RAM minimal.
- **Party Sync & Local History:** Tamper-checked `LW1-` invite codes with Passcode or Animal Picture locks, Overwatch Party Server prediction, indefinite client-only match/party history, and 1-click Discord recaps.

## Project Evolution

- **Phase 1 (`legacy/phase1-powershell/`):** Original PowerShell CLI proof-of-concept for WFP filtering and ETW match detection.
- **Phase 2 (`src/`):** Native `.NET 10` + `WinUI 3` Windows 11 desktop application with 20 automated xUnit v3 tests.
- **Phase 3 (`server/` — *In Progress*):** Unified Cloudflare Workers + SQLite Durable Objects WebSocket Party Relay and LWDB Discord Bot.

## Building From Source (Windows 11 x64)

1. Install **.NET 10 SDK** (x64).
2. Run `.\scripts\Setup-Phase21Assets.ps1`, `.\scripts\Setup-Phase22Assets.ps1`, and `.\scripts\Setup-Phase23Audio.ps1`.
3. Run tests and build:

```powershell
dotnet test --project tests\LightWatch.Core.Tests\LightWatch.Core.Tests.csproj -c Debug
dotnet build src\LightWatch.App\LightWatch.App.csproj -c Debug
