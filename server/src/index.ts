// File: Project-LightWatch-App/server/src/index.ts
// Purpose: Main Cloudflare Worker router for LWS (PartyRoom + ServerIntelHub SQLite DOs),
//          LWDB (Discord HTTP Interactions + VC/DM invite APIs), and /open# Auto-Link bridge.

import { PartyRoom } from "./partyRoom";
import { ServerIntelHub } from "./serverIntel";
import {
  handleBindRedeem,
  handleDiscordInteraction,
  handleDesktopShareParty,
  handleDesktopInviteUser,
  type DiscordEnv,
} from "./discord";

export { PartyRoom, ServerIntelHub };

interface Env extends DiscordEnv {
  PARTY_ROOM: DurableObjectNamespace<PartyRoom>;
  SERVER_INTEL: DurableObjectNamespace<ServerIntelHub>;
}

const OPEN_BRIDGE_HTML = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<meta name="referrer" content="no-referrer" />
<title>Project LightWatch</title>
<style>
  :root { --bg:#0A111D; --card:#111B2D; --ivory:#F4F1EA; --muted:#9FB0C7; --gold:#D9B35F; --cyan:#28C8FF; }
  * { box-sizing:border-box; }
  html, body { height:100%; width:100%; margin:0; }
  body { display:flex; align-items:center; justify-content:center; background:radial-gradient(circle at 75% 20%, #13253F 0%, var(--bg) 58%); color:var(--ivory); font-family:Segoe UI,system-ui,sans-serif; padding:20px; }
  .card { width:100%; max-width:500px; background:var(--card); border:1px solid rgba(217,179,95,0.45); border-radius:14px; padding:28px; box-shadow:0 20px 60px rgba(0,0,0,.55); text-align:center; }
  .eyebrow { font-size:11px; letter-spacing:.14em; text-transform:uppercase; color:var(--gold); font-weight:700; margin-bottom:8px; }
  h1 { margin:0 0 8px; font-size:22px; font-weight:600; }
  p { margin:0 0 18px; color:var(--muted); font-size:13.5px; line-height:1.5; }
  .codebox { display:none; background:#070C15; border:1px solid rgba(40,200,255,.35); border-radius:9px; padding:12px 14px; font-family:Consolas,monospace; font-size:13px; color:#67E8F9; word-break:break-all; user-select:all; margin-bottom:16px; text-align:left; }
  .codebox.visible { display:block; }
  .stack { display:flex; flex-direction:column; gap:10px; }
  button { cursor:pointer; border-radius:8px; padding:11px 16px; font-weight:700; font-size:13px; border:1px solid transparent; transition:opacity .15s; width:100%; }
  button:hover { opacity:.9; }
  .primary { background:linear-gradient(135deg,#38D3FF,#1BA6E8); color:#07101A; border-color:rgba(217,179,95,.8); }
  .secondary { background:#18243A; color:var(--ivory); border-color:rgba(217,179,95,.5); }
  .note { margin-top:14px; font-size:11.5px; color:#7D90AB; }
</style>
</head>
<body>
  <div class="card">
    <div class="eyebrow">Project LightWatch • Zero-Logging Bridge</div>
    <h1 id="title">Opening Project LightWatch…</h1>
    <p id="subtitle">Launching your desktop app now. Your code stays inside your browser and is never logged by our server.</p>
    <div class="codebox" id="codeBox"></div>
    <div class="stack">
      <button class="primary" id="copyBtn" type="button">Didn't bind? Copy code to manually bind</button>
      <button class="secondary" id="launchBtn" type="button">Open LightWatch App Again</button>
    </div>
    <div class="note" id="statusNote">You can safely close this tab once LightWatch responds.</div>
  </div>
<script>
  const hash = new URLSearchParams(window.location.hash.replace(/^#/, ""));
  const bindCode = hash.get("bind");
  const squadCode = hash.get("squad");
  const isBind = Boolean(bindCode);
  const code = bindCode || squadCode || "";
  const deepLink = isBind
    ? "lightwatch://bind/" + encodeURIComponent(code)
    : squadCode
      ? "lightwatch://join/" + encodeURIComponent(code)
      : "";

  const title = document.getElementById("title");
  const subtitle = document.getElementById("subtitle");
  const codeBox = document.getElementById("codeBox");
  const copyBtn = document.getElementById("copyBtn");
  const launchBtn = document.getElementById("launchBtn");
  const statusNote = document.getElementById("statusNote");

  if (!code) {
    title.textContent = "No LightWatch Code Found";
    subtitle.textContent = "Run /lw bind or /lw squad in Discord and click the button under the reply.";
    copyBtn.disabled = true;
    launchBtn.disabled = true;
  } else {
    const defaultCopyLabel = isBind
      ? "Didn't bind? Copy code to manually bind"
      : "Didn't open? Copy squad code";
    copyBtn.textContent = defaultCopyLabel;
    codeBox.textContent = code;

    const triggerApp = () => {
      if (!deepLink) return;
      window.location.href = deepLink;
      setTimeout(() => {
        title.textContent = "Check your LightWatch app";
        subtitle.textContent = isBind
          ? "We handed your link directly to Project LightWatch. You can safely close this tab."
          : "We sent squad code " + code + " directly to Project LightWatch. You can safely close this tab.";
        try { window.close(); } catch {}
      }, 650);
    };

    copyBtn.addEventListener("click", async () => {
      codeBox.classList.add("visible");
      try {
        await navigator.clipboard.writeText(code);
        copyBtn.textContent = "Copied! Paste it inside LightWatch";
        statusNote.textContent = isBind
          ? "Paste into LightWatch → Discord tab and click Link Discord."
          : "Paste into LightWatch → Squad → Join a Squad.";
        setTimeout(() => (copyBtn.textContent = defaultCopyLabel), 2600);
      } catch {
        statusNote.textContent = "Select the code box above and press Ctrl+C.";
      }
    });

    launchBtn.addEventListener("click", triggerApp);
    setTimeout(triggerApp, 150);
  }
</script>
</body>
</html>`;

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);

    // 1. Health & Privacy Transparency Endpoint
    if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/health")) {
      return Response.json({
        service: "Project LightWatch Sync Server (LWS), Server Intel Hub & Discord Bot (LWDB)",
        status: "online",
        storage: "ephemeral squad rooms + zero-PII aggregate server reliability only",
        version: "0.2.6-beta-1",
      });
    }

    // 2. Zero-Logging Browser Bridge (/open#bind=... or #squad=...)
    if (request.method === "GET" && url.pathname === "/open") {
      return new Response(OPEN_BRIDGE_HTML, {
        status: 200,
        headers: {
          "Content-Type": "text/html; charset=utf-8",
          "Cache-Control": "public, max-age=60, stale-while-revalidate=300",
          "Referrer-Policy": "no-referrer",
        },
      });
    }

    // 3. Server IP Database Sync, Reliability Rankings & Spillover Feedback (/api/db/*)
    if (
      url.pathname === "/api/db/reliability" ||
      url.pathname === "/api/db/feedback" ||
      url.pathname === "/api/db/servers.json"
    ) {
      const intelStub = env.SERVER_INTEL.get(env.SERVER_INTEL.idFromName("GLOBAL_INTEL_V1"));
      return intelStub.fetch(request);
    }

    // 4. Friendly GET response for /discord
    if (request.method === "GET" && url.pathname === "/discord") {
      return Response.json({
        service: "Project LightWatch Discord Bot (LWDB)",
        endpoint: "/discord",
        method: "POST only (Discord HTTP Interactions with Ed25519 signature verification)",
        status: "online",
      });
    }

    // 5. Live WebSocket Party Room (/room/:roomId)
    const roomMatch = url.pathname.match(/^\/room\/([A-Za-z0-9_-]{4,24})$/);
    if (roomMatch) {
      const roomId = roomMatch[1].replace(/-/g, "").toUpperCase();
      const stub = env.PARTY_ROOM.get(env.PARTY_ROOM.idFromName(roomId));
      return stub.fetch(request);
    }

    // 6. Ephemeral Short-Code Room API (/api/room/:roomId/{info|join|panic})
    const roomApiMatch = url.pathname.match(/^\/api\/room\/([A-Za-z0-9_-]{4,24})\/(info|join|panic)$/);
    if (roomApiMatch) {
      const roomId = roomApiMatch[1].replace(/-/g, "").toUpperCase();
      const stub = env.PARTY_ROOM.get(env.PARTY_ROOM.idFromName(roomId));
      return stub.fetch(request);
    }

    // 7. Zero-OAuth /lw bind Redemption (/api/bind/redeem)
    if (url.pathname === "/api/bind/redeem" && request.method === "POST") {
      return handleBindRedeem(request, env);
    }

    // 8. Desktop Discord Share & Direct Team-Up History Invites
    if (url.pathname === "/api/discord/share-party" && request.method === "POST") {
      return handleDesktopShareParty(request, env);
    }
    if (url.pathname === "/api/discord/invite-user" && request.method === "POST") {
      return handleDesktopInviteUser(request, env);
    }

    // 9. Discord HTTP Interactions (/discord)
    if (url.pathname === "/discord" && request.method === "POST") {
      return handleDiscordInteraction(request, env);
    }

    return new Response("Not Found", { status: 404 });
  },
};