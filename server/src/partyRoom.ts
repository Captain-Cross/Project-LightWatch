// File: Project-LightWatch-App/server/src/partyRoom.ts
// Purpose: Hardened hibernating SQLite-backed Durable Object for one live LightWatch party room.
//          Zero permanent storage: room auth hash, member roster, and rate-limit state live
//          strictly on active WebSocket attachments and vanish when all teammates disconnect.

import { DurableObject } from "cloudflare:workers";

export interface MemberAttachment {
  memberId: string;
  clientId: string;
  roomTokenHash: string;
  displayName: string;
  role: "LEADER" | "MEMBER";
  accentColorHex: string;
  avatarUrl?: string;
  pings: Record<string, number>;
  blockedCodes: string[];
  joinedAtUtc: string;
  rateWindowStartMs: number;
  rateWindowCount: number;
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
const RATE_WINDOW_MS = 10_000;
const RATE_MAX_MESSAGES = 15;
const MIN_TOKEN_LENGTH = 16;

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
    const providedToken = (
      request.headers.get("X-LightWatch-Token") ??
      url.searchParams.get("token") ??
      ""
    ).trim();

    if (providedToken.length < MIN_TOKEN_LENGTH) {
      return new Response("Missing or invalid room token", { status: 401 });
    }

    const tokenHash = await sha256Hex(providedToken);
    const activeSockets = this.ctx.getWebSockets();
    const existingTokenHash = this.getActiveRoomTokenHash(activeSockets);

    // Optional REST trigger for synced Panic Reset fallback (requires matching active room token)
    if (request.method === "POST" && url.pathname.endsWith("/panic")) {
      if (!existingTokenHash || !constantTimeEqual(existingTokenHash, tokenHash)) {
        return new Response("Unauthorized room panic request", { status: 401 });
      }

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

    // If room already has active members, verify the joiner holds the exact room token
    if (existingTokenHash && !constantTimeEqual(existingTokenHash, tokenHash)) {
      return new Response("Invalid room token", { status: 401 });
    }

    // Reconnect deduplication: replace any existing ghost socket with the same clientId
    const clientId = sanitizeClientId(url.searchParams.get("cid")) || crypto.randomUUID().slice(0, 12);
    let activeCount = 0;
    for (const sock of activeSockets) {
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (att && att.clientId === clientId) {
        try {
          sock.close(1000, "Replaced by reconnect");
        } catch {}
      } else {
        activeCount++;
      }
    }

    if (activeCount >= MAX_PARTY_SIZE) {
      return new Response("Party room is full (6/6 max)", { status: 403 });
    }

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    const roleParam = url.searchParams.get("role")?.toUpperCase();
    const initialAttachment: MemberAttachment = {
      memberId: crypto.randomUUID().slice(0, 8),
      clientId,
      roomTokenHash: existingTokenHash ?? tokenHash,
      displayName: sanitizeLabel(url.searchParams.get("name"), `Teammate ${activeCount + 1}`),
      role: roleParam === "LEADER" || activeCount === 0 ? "LEADER" : "MEMBER",
      accentColorHex: sanitizeHex(url.searchParams.get("color")),
      pings: {},
      blockedCodes: [],
      joinedAtUtc: new Date().toISOString(),
      rateWindowStartMs: Date.now(),
      rateWindowCount: 0,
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

    const current = ws.deserializeAttachment() as MemberAttachment | null;
    if (!current) {
      ws.close(1008, "Missing session state");
      return;
    }

    // Sliding-window rate limit per socket
    const now = Date.now();
    let windowStart = current.rateWindowStartMs || now;
    let windowCount = current.rateWindowCount || 0;
    if (now - windowStart > RATE_WINDOW_MS) {
      windowStart = now;
      windowCount = 1;
    } else {
      windowCount++;
      if (windowCount > RATE_MAX_MESSAGES) {
        ws.send(JSON.stringify({ type: "error", message: "Rate limit exceeded; slow down updates." }));
        return;
      }
    }

    const rateUpdated: MemberAttachment = {
      ...current,
      rateWindowStartMs: windowStart,
      rateWindowCount: windowCount,
    };
    ws.serializeAttachment(rateUpdated);

    let packet: IncomingPacket;
    try {
      packet = JSON.parse(raw) as IncomingPacket;
    } catch {
      return;
    }

    switch (packet.type) {
      case "hello": {
        const updated: MemberAttachment = {
          ...rateUpdated,
          displayName: sanitizeLabel(packet.displayName, rateUpdated.displayName),
          role: packet.role === "LEADER" ? "LEADER" : rateUpdated.role,
          accentColorHex: sanitizeHex(packet.accentColorHex ?? rateUpdated.accentColorHex),
          avatarUrl: sanitizeAvatarUrl(packet.avatarUrl) ?? rateUpdated.avatarUrl,
          pings: sanitizePings(packet.pings) ?? rateUpdated.pings,
          blockedCodes: sanitizeCodes(packet.blockedCodes) ?? rateUpdated.blockedCodes,
        };
        ws.serializeAttachment(updated);
        this.broadcastRoster();
        break;
      }

      case "pings": {
        const cleanPings = sanitizePings(packet.pings);
        if (cleanPings) {
          ws.serializeAttachment({ ...rateUpdated, pings: cleanPings });
          this.broadcastRoster();
        }
        break;
      }

      case "rules": {
        const cleanCodes = sanitizeCodes(packet.blockedCodes) ?? [];
        ws.serializeAttachment({ ...rateUpdated, blockedCodes: cleanCodes });
        this.broadcastJson(
          {
            type: "rules_sync",
            from: rateUpdated.displayName,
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
          triggeredBy: sanitizeLabel(packet.triggeredBy, rateUpdated.displayName),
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

  private getActiveRoomTokenHash(sockets: WebSocket[]): string | null {
    for (const sock of sockets) {
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (att && att.roomTokenHash) return att.roomTokenHash;
    }
    return null;
  }

  private broadcastRoster(exclude?: WebSocket): void {
    const publicMembers: Array<Omit<MemberAttachment, "roomTokenHash" | "rateWindowStartMs" | "rateWindowCount">> = [];
    const ruleSets = new Set<string>();

    for (const sock of this.ctx.getWebSockets()) {
      if (sock === exclude) continue;
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (!att) continue;

      // Include Passive members ("") so an Armed leader + Passive teammate triggers mismatch alert
      ruleSets.add([...att.blockedCodes].sort().join(","));

      publicMembers.push({
        memberId: att.memberId,
        clientId: att.clientId,
        displayName: att.displayName,
        role: att.role,
        accentColorHex: att.accentColorHex,
        avatarUrl: att.avatarUrl,
        pings: att.pings,
        blockedCodes: att.blockedCodes,
        joinedAtUtc: att.joinedAtUtc,
      });
    }

    this.broadcastJson(
      {
        type: "roster",
        members: publicMembers,
        hasRuleMismatch: publicMembers.length > 1 && ruleSets.size > 1,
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

async function sha256Hex(input: string): Promise<string> {
  const buf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(input));
  return Array.from(new Uint8Array(buf))
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}

function constantTimeEqual(a: string, b: string): boolean {
  const ab = new TextEncoder().encode(a);
  const bb = new TextEncoder().encode(b);
  if (ab.length !== bb.length) return false;
  let diff = 0;
  for (let i = 0; i < ab.length; i++) {
    diff |= ab[i] ^ bb[i];
  }
  return diff === 0;
}

function sanitizeClientId(raw: string | null | undefined): string {
  if (!raw) return "";
  return raw.trim().replace(/[^A-Za-z0-9_-]/g, "").slice(0, 24);
}

function sanitizeLabel(raw: string | null | undefined, fallback: string): string {
  if (!raw || !raw.trim()) return fallback;
  return raw.trim().replace(/[^\w\s.\-()]/g, "").slice(0, 32) || fallback;
}

function sanitizeHex(raw: string | null | undefined): string {
  if (raw && /^#[0-9A-Fa-f]{6}$/.test(raw.trim())) return raw.trim().toUpperCase();
  return "#28C8FF";
}

function sanitizeAvatarUrl(raw: string | undefined): string | undefined {
  if (!raw || typeof raw !== "string") return undefined;
  const trimmed = raw.trim().slice(0, 256);
  if (trimmed.startsWith("https://cdn.discordapp.com/")) return trimmed;
  return undefined;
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