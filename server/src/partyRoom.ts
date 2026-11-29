// File: Project-LightWatch-App/server/src/partyRoom.ts
// Purpose: Hibernating SQLite-backed Durable Object managing one live LightWatch party room.
//          Zero permanent storage: member state lives only on active WebSocket attachments
//          and disappears the instant all teammates disconnect.

import { DurableObject } from "cloudflare:workers";

export interface MemberAttachment {
  memberId: string;
  displayName: string;
  role: "LEADER" | "MEMBER";
  accentColorHex: string;
  avatarUrl?: string;
  pings: Record<string, number>;
  blockedCodes: string[];
  joinedAtUtc: string;
}

interface IncomingPacket {
  type: "hello" | "pings" | "rules" | "panic";
  displayName?: string;
  role?: "LEADER" | "MEMBER";
  accentColorHex?: string;
  avatarUrl?: string;
  pings?: Record<string, number>;
  blockedCodes?: string[];
  dbVersion?: string;
  triggeredBy?: string;
}

const MAX_PARTY_SIZE = 6;
const MAX_MESSAGE_BYTES = 8192;

export class PartyRoom extends DurableObject<unknown> {
  constructor(ctx: DurableObjectState, env: unknown) {
    super(ctx, env);
    // Keepalive "ping" -> "pong" handled at the edge without waking the Durable Object
    this.ctx.setWebSocketAutoResponse(
      new WebSocketRequestResponsePair("ping", "pong")
    );
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);

    // Optional REST trigger for synced Panic Reset fallback
    if (request.method === "POST" && url.pathname.endsWith("/panic")) {
      const body = (await request.json().catch(() => ({}))) as {
        triggeredBy?: string;
        roomId?: string;
      };
      this.broadcastJson({
        type: "panic",
        roomId: body.roomId ?? "",
        triggeredBy: sanitizeLabel(body.triggeredBy, "Teammate"),
        timestampUtc: new Date().toISOString(),
      });
      return Response.json({ ok: true });
    }

    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") {
      return new Response("Expected WebSocket upgrade", { status: 426 });
    }

    const activeSockets = this.ctx.getWebSockets();
    if (activeSockets.length >= MAX_PARTY_SIZE) {
      return new Response("Party room is full (6/6 max)", { status: 403 });
    }

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    const roleParam = url.searchParams.get("role")?.toUpperCase();
    const initialAttachment: MemberAttachment = {
      memberId: crypto.randomUUID().slice(0, 8),
      displayName: sanitizeLabel(url.searchParams.get("name"), `Teammate ${activeSockets.length + 1}`),
      role: roleParam === "LEADER" || activeSockets.length === 0 ? "LEADER" : "MEMBER",
      accentColorHex: sanitizeHex(url.searchParams.get("color")),
      pings: {},
      blockedCodes: [],
      joinedAtUtc: new Date().toISOString(),
    };

    this.ctx.acceptWebSocket(server);
    server.serializeAttachment(initialAttachment);

    this.broadcastRoster();

    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): Promise<void> {
    const raw = typeof message === "string" ? message : new TextDecoder().decode(message);
    if (raw.length > MAX_MESSAGE_BYTES) {
      ws.send(JSON.stringify({ type: "error", message: "Payload too large" }));
      return;
    }

    let packet: IncomingPacket;
    try {
      packet = JSON.parse(raw) as IncomingPacket;
    } catch {
      return;
    }

    const current: MemberAttachment = (ws.deserializeAttachment() as MemberAttachment | null) ?? {
      memberId: crypto.randomUUID().slice(0, 8),
      displayName: "Teammate",
      role: "MEMBER" as const,
      accentColorHex: "#28C8FF",
      pings: {},
      blockedCodes: [],
      joinedAtUtc: new Date().toISOString(),
    };

    switch (packet.type) {
      case "hello": {
        const updated: MemberAttachment = {
          ...current,
          displayName: sanitizeLabel(packet.displayName, current.displayName),
          role: packet.role === "LEADER" ? "LEADER" : current.role,
          accentColorHex: sanitizeHex(packet.accentColorHex ?? current.accentColorHex),
          avatarUrl: typeof packet.avatarUrl === "string" ? packet.avatarUrl.slice(0, 256) : current.avatarUrl,
          pings: sanitizePings(packet.pings) ?? current.pings,
          blockedCodes: sanitizeCodes(packet.blockedCodes) ?? current.blockedCodes,
        };
        ws.serializeAttachment(updated);
        this.broadcastRoster();
        break;
      }

      case "pings": {
        const cleanPings = sanitizePings(packet.pings);
        if (cleanPings) {
          ws.serializeAttachment({ ...current, pings: cleanPings });
          this.broadcastRoster();
        }
        break;
      }

      case "rules": {
        const cleanCodes = sanitizeCodes(packet.blockedCodes) ?? [];
        ws.serializeAttachment({ ...current, blockedCodes: cleanCodes });
        this.broadcastJson(
          {
            type: "rules_sync",
            from: current.displayName,
            blockedCodes: cleanCodes,
            dbVersion: typeof packet.dbVersion === "string" ? packet.dbVersion.slice(0, 32) : "",
            timestampUtc: new Date().toISOString(),
          },
          ws
        );
        this.broadcastRoster();
        break;
      }

      case "panic": {
        this.broadcastJson({
          type: "panic",
          triggeredBy: sanitizeLabel(packet.triggeredBy, current.displayName),
          timestampUtc: new Date().toISOString(),
        });
        break;
      }
    }
  }

  async webSocketClose(ws: WebSocket, code: number, reason: string): Promise<void> {
    try {
      ws.close(code, reason);
    } catch {}
    this.broadcastRoster(ws);
  }

  async webSocketError(ws: WebSocket): Promise<void> {
    try {
      ws.close(1011, "Socket error");
    } catch {}
    this.broadcastRoster(ws);
  }

  private broadcastRoster(exclude?: WebSocket): void {
    const members: MemberAttachment[] = [];
    for (const sock of this.ctx.getWebSockets()) {
      if (sock === exclude) continue;
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (att) members.push(att);
    }

    // Detect if any two connected teammates have mismatched blocklists
    const ruleSets = new Set(
      members
        .filter((m) => m.blockedCodes.length > 0)
        .map((m) => [...m.blockedCodes].sort().join(","))
    );

    this.broadcastJson(
      {
        type: "roster",
        members,
        hasRuleMismatch: ruleSets.size > 1,
        timestampUtc: new Date().toISOString(),
      },
      exclude
    );
  }

  private broadcastJson(payload: unknown, exclude?: WebSocket): void {
    const serialized = JSON.stringify(payload);
    for (const sock of this.ctx.getWebSockets()) {
      if (sock === exclude) continue;
      try {
        sock.send(serialized);
      } catch {}
    }
  }
}

function sanitizeLabel(raw: string | null | undefined, fallback: string): string {
  if (!raw || !raw.trim()) return fallback;
  return raw.trim().replace(/[^\w\s.\-()]/g, "").slice(0, 32) || fallback;
}

function sanitizeHex(raw: string | null | undefined): string {
  if (raw && /^#[0-9A-Fa-f]{6}$/.test(raw.trim())) return raw.trim().toUpperCase();
  return "#28C8FF";
}

function sanitizePings(raw: Record<string, number> | undefined): Record<string, number> | null {
  if (!raw || typeof raw !== "object") return null;
  const out: Record<string, number> = {};
  let count = 0;
  for (const [k, v] of Object.entries(raw)) {
    if (count >= 25) break;
    if (/^[a-z0-9]{2,8}$/i.test(k) && typeof v === "number" && v > 0 && v < 1500) {
      out[k.toLowerCase()] = Math.round(v);
      count++;
    }
  }
  return out;
}

function sanitizeCodes(raw: string[] | undefined): string[] | null {
  if (!Array.isArray(raw)) return null;
  return raw
    .filter((c) => typeof c === "string" && /^[a-z0-9]{2,8}$/i.test(c))
    .map((c) => c.toLowerCase())
    .slice(0, 25);
}


