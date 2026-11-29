// File: Project-LightWatch-App/server/src/index.ts
// Purpose: Main Cloudflare Worker entry point routing:
//          - GET  /health                  -> uptime & privacy status
//          - GET  /room/:roomId            -> WebSocket PartyRoom Durable Object
//          - POST /api/room/:roomId/panic  -> REST fallback for synced Panic Reset
//          - POST /api/bind/redeem         -> Zero-OAuth /lw bind code verifier
//          - POST /discord                 -> LightWatch-Beta Discord HTTP Interactions

import { PartyRoom } from "./partyRoom";
import { handleBindRedeem, handleDiscordInteraction, type DiscordEnv } from "./discord";

export { PartyRoom };

interface Env extends DiscordEnv {
  PARTY_ROOM: DurableObjectNamespace<PartyRoom>;
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);

    // 1. Health & Privacy Transparency Endpoint
    if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/health")) {
      return Response.json({
        service: "Project LightWatch Party Relay & LWDB",
        status: "online",
        storage: "ephemeral-only (zero match history or user logs stored)",
        version: "2.3.0",
      });
    }

    // 2. Live WebSocket Party Room (/room/ABCD1234)
    const roomMatch = url.pathname.match(/^\/room\/([A-Za-z0-9_-]{4,24})$/);
    if (roomMatch) {
      const roomId = roomMatch[1].toUpperCase();
      const stub = env.PARTY_ROOM.get(env.PARTY_ROOM.idFromName(roomId));
      return stub.fetch(request);
    }

    // 3. Synced Panic Reset REST fallback (/api/room/ABCD1234/panic)
    const panicMatch = url.pathname.match(/^\/api\/room\/([A-Za-z0-9_-]{4,24})\/panic$/);
    if (panicMatch && request.method === "POST") {
      const roomId = panicMatch[1].toUpperCase();
      const stub = env.PARTY_ROOM.get(env.PARTY_ROOM.idFromName(roomId));
      return stub.fetch(request);
    }

    // 4. Zero-OAuth /lw bind Redemption (/api/bind/redeem)
    if (url.pathname === "/api/bind/redeem" && request.method === "POST") {
      return handleBindRedeem(request, env);
    }

    // 5. Discord HTTP Interactions (/discord)
    if (url.pathname === "/discord" && request.method === "POST") {
      return handleDiscordInteraction(request, env);
    }

    return new Response("Not Found", { status: 404 });
  },
};