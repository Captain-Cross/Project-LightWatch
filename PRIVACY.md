# Privacy Policy — Project LightWatch (LW, LWS & LWDB)

Last updated: November 29, 2026

Project LightWatch is free, open-source software (GPL-3.0) engineered around a **local-first, zero-PII** architecture. This policy covers the **LightWatch Desktop App (`LW`)**, the **LightWatch Sync Server (`LWS`)**, and the **LightWatch Discord Bot (`LWDB`)**.

## 1. Data That Stays 100% Local on Your PC

The following data is stored exclusively inside your local application directory and is **never** uploaded to Project LightWatch servers:

- Your indefinite Match History and Team-Up History (`data/local_history.json`).
- Your server preferences, custom profiles, hotkeys, and Overwatch install paths (`config/app_settings.json`).
- Local raw traceroutes and live diagnostic console logs.

## 2. Ephemeral Party Sync Data (`LWS`)

When you explicitly create or join a Party room, `LW` opens an encrypted WebSocket (`WSS` / TLS 1.3) connection to our Cloudflare Workers Durable Object (`lightwatch-relay.project-lightwatch.workers.dev`).

- **Processed in memory only:** Room ID, your chosen display name and accent color (or linked Discord display name/avatar URL), active blocked datacenter codes, numeric datacenter ping averages (for Overwatch Party Server prediction), and synced Panic Reset triggers.
- **Zero persistent storage:** Room data exists solely on active WebSocket attachments and is permanently discarded the moment all teammates disconnect. No database rows, IP logs, or session histories are saved.

## 3. Discord Bot (`LWDB`) Data Handling

- **Zero chat reading:** `LWDB` operates exclusively over Discord's HTTP Interactions API (`POST /discord`). The Message Content, Server Members, and Presence intents are disabled.
- **Private by default:** Replies to `/lw bind`, `/lw status`, `/lw help`, and private `/lw squad` invocations use Discord's Ephemeral flag (`flags: 64`), visible only to you and excluded from channel history and web search indexing.
- **Zero OAuth:** `/lw bind` generates a stateless, cryptographically signed 10-minute code containing only your Discord display name and public avatar CDN URL. `LWDB` never requests your email, Discord OAuth token, or server list, and stores no Discord user records.

## 4. Optional User-Initiated Diagnostic Exports

If you choose to inspect and submit an anonymous server/routing report from the **Privacy** tab, `PrivacySanitizer` enforces a hardcoded minimum cut of traceroute hops 1–4, strips all RFC1918/CGNAT/loopback and user public IPs, converts transit hops strictly to ASN numbers, rounds timestamps to the UTC hour, and runs an automated PII leak audit before saving locally. Nothing is transmitted automatically.

## 5. Third-Party Infrastructure

- **Google Cloud (`gstatic.com`) & AWS (`amazonaws.com`):** Queried read-only by your client over HTTPS to download public cloud IP prefix lists.
- **GitHub (`raw.githubusercontent.com`):** Queried read-only to check for `data/servers.json` updates.
- **Cloudflare Workers:** Hosts `LWS` and `LWDB` endpoints with standard TLS 1.3 transport security.

## 6. Contact & Data Requests

Because Project LightWatch stores zero personal accounts or persistent user records on any server, uninstalling the app or unlinking Discord inside the **Discord** tab immediately removes all local data. For privacy questions, open an issue at `https://github.com/Captain-Cross/Project-LightWatch/issues` or email `CaptainCrossHere@gmail.com`.

