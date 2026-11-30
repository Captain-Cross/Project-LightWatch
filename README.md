# Project LightWatch

**App-scoped Overwatch 2 datacenter controller, passive ETW match tracker, and live squad sync utility for Windows 11 (x64).**

> **Player Safety First:** LightWatch never reads game memory, never modifies game files, never injects into `Overwatch.exe`, and never installs packet-interception drivers (WinDivert/Npcap). All routing uses native Windows Filtering Platform (WFP) rules scoped strictly to `Overwatch.exe` and passive OS-level ETW network telemetry.

## Features

- **3-State Instant Server Control:** Click any datacenter to mark **Preferred** (Smart Force), **Blocked**, or **Default** — zero Apply button, sub-5ms Panic Reset (`RCtrl + RAlt + Left`).
- **Live Official Cloud Feeds + Relay Containment:** Automatically merges official Google Cloud (`cloud.json`) and AWS (`ip-ranges.json`) prefixes, blocks cross-region Blizzard `AS57976` edge relays (`137.221.64.0/18`) on UDP game ports, and exempts Battle.net login endpoints at weight 15.
- **Natural Earth Holographic Map & Live Console:** Offline 1:110m vector world map plus an optional live engine console (`Advanced Log Mode`).
- **Zero-FPS-Drop Architecture:** Pins to the last logical CPU thread, enables Windows 11 EcoQoS, enforces a 5% CPU hard cap via Job Objects, and keeps active private RAM minimal.
- **Live Party Sync (LWS) & Discord Bot (LWDB):** Tamper-checked `LW1-` invite codes with Passcode or Animal Picture locks, real-time Cloudflare WebSocket party rooms, Overwatch Party Server prediction, indefinite local-only match/party history, and zero-OAuth `/lw bind` linking.

## Network & Privacy Disclosure

Radical transparency is a core requirement of Project LightWatch. Every network connection the app makes is documented below:

| Feature | Talks to a Server? | What Is Sent | What Is NEVER Sent or Stored |
| :--- | :--- | :--- | :--- |
| **Server Blocking (WFP) & Ping Tests** | **No** *(direct TCP pings only)* | Standard TCP handshake pings to cloud anchors | Zero user data, zero game packets, zero memory reads |
| **Official Cloud IP Feeds & DB Sync** | **Read-only HTTPS** (`gstatic.com`, `amazonaws.com`, GitHub) | Standard GET requests for public IP lists and `data/servers.json` | No user identifiers, no telemetry, no IP logging |
| **Party Sync (`LWS` — Cloudflare Worker)** | **Only while in an active Party** | Room ID, chosen display name & accent color, blocked server codes, per-datacenter ping numbers (for group server prediction), and Panic Reset trigger — **wiped when the room closes** | BattleTag/Overwatch account, match history, Discord token/email, or permanent logs |
| **Discord Bot (`LWDB`)** | **Only when you run `/lw`** | Slash command inputs; replies are **Ephemeral** (private to you, not web-indexed) by default | Never reads channel chat (Message Content Intent is OFF) |
| **Match & Party History** | **Never (100% Local)** | Stored strictly in `data/local_history.json` on your PC | Never uploaded to any server |

For full legal and Discord bot details, see [PRIVACY.md](PRIVACY.md) and [TERMS.md](TERMS.md).

## Architecture

- **`src/LightWatch.Core/`:** `.NET 10` core engine (WFP, ETW, Raw Input hotkeys, Prober, Cloud Sync, Privacy Sanitizer, Local History, and WebSocket Party Relay client) with 20 automated xUnit v3 tests.
- **`src/LightWatch.App/`:** Native `WinUI 3` Windows 11 desktop application.
- **`server/`:** Unified Cloudflare Worker (`LWS` hibernating SQLite Durable Objects `PartyRoom` + `LWDB` Discord HTTP Interactions bot).

## Building From Source (Windows 11 x64)

1. Install **.NET 10 SDK** (x64).
2. Run the asset setup scripts (`.\scripts\Setup-Phase21Assets.ps1`, `.\scripts\Setup-Phase22Assets.ps1`, and `.\scripts\Setup-Phase23Audio.ps1`).
3. Run tests and build:

```powershell
dotnet test --project tests\LightWatch.Core.Tests\LightWatch.Core.Tests.csproj -c Debug
dotnet build src\LightWatch.App\LightWatch.App.csproj -c Debug
```
