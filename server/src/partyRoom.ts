// File: Project-LightWatch-App/server/src/partyRoom.ts
// Purpose: Hardened hibernating Durable Object for one live LightWatch squad room.
//          Supports 6-char codes, randomized Animal Lock with 3-try lockout (429),
//          live update_auth, leader disband/kick/promote, and zero permanent disk storage.

import { DurableObject } from "cloudflare:workers";

export interface RoomManifest {
  roomToken: string;
  dbVersion: string;
  blockedCodes: string[];
  preferredCodes: string[];
  lockMode: number; // 0=None, 1=Passcode, 2=AnimalPicture
  lockSalt?: string;
  lockHash?: string;
  animalChoices?: string[];
  allowPublic: boolean;
  leaderName: string;
}

export interface MemberAttachment {
  memberId: string;
  clientId: string;
  discordUserId?: string;
  roomTokenHash: string;
  displayName: string;
  role: "LEADER" | "MEMBER";
  accentColorHex: string;
  avatarUrl?: string;
  pings: Record<string, number>;
  blockedCodes: string[];
  preferredCodes: string[];
  joinedAtUtc: string;
  rateWindowStartMs: number;
  rateWindowCount: number;
  roomManifest?: RoomManifest;
}

interface IncomingPacket {
  type: "hello" | "pings" | "rules" | "panic" | "disband" | "kick" | "promote" | "update_auth";
  displayName?: string;
  role?: "LEADER" | "MEMBER";
  accentColorHex?: string;
  avatarUrl?: string;
  discordUserId?: string;
  pings?: Record<string, number>;
  blockedCodes?: string[];
  preferredCodes?: string[];
  dbVersion?: string;
  triggeredBy?: string;
  lockMode?: number;
  lockSalt?: string;
  lockHash?: string;
  animalChoices?: string[];
  allowPublic?: boolean;
  targetClientId?: string;
}

const MAX_PARTY_SIZE = 6;
const MAX_MESSAGE_BYTES = 8192;
const RATE_WINDOW_MS = 10_000;
const RATE_MAX_MESSAGES = 18;
const MIN_TOKEN_LENGTH = 16;
const MAX_UNLOCK_ATTEMPTS = 3;
const LOCKOUT_DURATION_MS = 5 * 60 * 1000;

export class PartyRoom extends DurableObject<unknown> {
  // Strictly ephemeral in-memory guards (never written to disk)
  private unlockFailures = new Map<string, { count: number; lockedUntilMs: number }>();
  private kickedClients = new Set<string>();

  constructor(ctx: DurableObjectState, env: unknown) {
    super(ctx, env);
    this.ctx.setWebSocketAutoResponse(
      new WebSocketRequestResponsePair("ping", "pong")
    );
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);
    const activeSockets = this.ctx.getWebSockets();

    if (activeSockets.length === 0) {
      this.unlockFailures.clear();
      this.kickedClients.clear();
    }

    // 1. GET /api/room/:roomId/info — Public safe metadata + randomized animal choices
    if (request.method === "GET" && url.pathname.endsWith("/info")) {
      const manifest = this.getActiveManifest(activeSockets);
      if (!manifest) {
        return Response.json(
          { active: false, message: "Squad room not found or leader has disbanded it." },
          { status: 404 }
        );
      }

      return Response.json({
        active: true,
        leaderName: manifest.leaderName,
        dbVersion: manifest.dbVersion,
        blockedCount: manifest.blockedCodes.length,
        lockMode: manifest.lockMode,
        animalChoices: manifest.lockMode === 2 ? (manifest.animalChoices ?? []) : [],
        allowPublic: manifest.allowPublic,
        memberCount: activeSockets.length,
        maxMembers: MAX_PARTY_SIZE,
      });
    }

    // 2. POST /api/room/:roomId/join — Server-side Passcode / Animal Lock verify with 3-try lockout
    if (request.method === "POST" && url.pathname.endsWith("/join")) {
      const manifest = this.getActiveManifest(activeSockets);
      if (!manifest) {
        return Response.json(
          { ok: false, message: "Squad room is no longer active." },
          { status: 404 }
        );
      }

      if (activeSockets.length >= MAX_PARTY_SIZE) {
        return Response.json(
          { ok: false, message: "Squad room is full (6/6 max)." },
          { status: 403 }
        );
      }

      const body = (await request.json().catch(() => ({}))) as {
        unlockSecret?: string;
        clientId?: string;
      };

      const callerCid = sanitizeClientId(body.clientId);
      if (callerCid && this.kickedClients.has(callerCid)) {
        return Response.json(
          { ok: false, attemptsRemaining: 0, message: "You were removed from this squad by the leader." },
          { status: 403 }
        );
      }

      const attemptKey =
        callerCid ||
        (await sha256Hex(request.headers.get("CF-Connecting-IP") ?? "anon")).slice(0, 16);

      const now = Date.now();
      const rec = this.unlockFailures.get(attemptKey);
      if (rec && rec.lockedUntilMs > now) {
        const minsLeft = Math.max(1, Math.ceil((rec.lockedUntilMs - now) / 60_000));
        return Response.json(
          {
            ok: false,
            lockMode: manifest.lockMode,
            attemptsRemaining: 0,
            message: `Too many wrong guesses (3/3 limit reached). Try again in ~${minsLeft} min or ask the leader to reset the lock.`,
          },
          { status: 429 }
        );
      }

      if (manifest.lockMode !== 0) {
        const secret = (body.unlockSecret ?? "").trim();
        if (!secret) {
          const used = rec?.count ?? 0;
          return Response.json(
            {
              ok: false,
              lockMode: manifest.lockMode,
              attemptsRemaining: Math.max(0, MAX_UNLOCK_ATTEMPTS - used),
              message:
                manifest.lockMode === 2
                  ? "This squad is protected by an Animal Picture Lock — pick the secret animal."
                  : "This squad is protected by a Passcode — enter the squad passcode.",
            },
            { status: 401 }
          );
        }

        const expectedHash = await computeLockHash(manifest.lockSalt ?? "", secret);
        if (!constantTimeEqual(expectedHash, manifest.lockHash ?? "")) {
          const nextCount = (rec && rec.lockedUntilMs <= now ? 0 : rec?.count ?? 0) + 1;
          const remaining = Math.max(0, MAX_UNLOCK_ATTEMPTS - nextCount);
          this.unlockFailures.set(attemptKey, {
            count: nextCount,
            lockedUntilMs: remaining === 0 ? now + LOCKOUT_DURATION_MS : 0,
          });

          const baseMsg =
            manifest.lockMode === 2
              ? "Wrong animal selected."
              : "Incorrect squad passcode.";

          return Response.json(
            {
              ok: false,
              lockMode: manifest.lockMode,
              attemptsRemaining: remaining,
              message:
                remaining === 0
                  ? `${baseMsg} 3/3 attempts used — locked out for 5 minutes.`
                  : `${baseMsg} (${remaining} attempt${remaining === 1 ? "" : "s"} left).`,
            },
            { status: remaining === 0 ? 429 : 401 }
          );
        }
      }

      // Clear any prior failed counter on successful unlock
      this.unlockFailures.delete(attemptKey);

      return Response.json({
        ok: true,
        roomToken: manifest.roomToken,
        dbVersion: manifest.dbVersion,
        blockedCodes: manifest.blockedCodes,
        preferredCodes: manifest.preferredCodes ?? [],
        lockMode: manifest.lockMode,
        allowPublic: manifest.allowPublic,
        leaderName: manifest.leaderName,
        attemptsRemaining: MAX_UNLOCK_ATTEMPTS,
      });
    }

    // All remaining endpoints require X-LightWatch-Token
    const providedToken = (
      request.headers.get("X-LightWatch-Token") ??
      url.searchParams.get("token") ??
      ""
    ).trim();

    if (providedToken.length < MIN_TOKEN_LENGTH) {
      return new Response("Missing or invalid room token", { status: 401 });
    }

    const tokenHash = await sha256Hex(providedToken);
    const existingTokenHash = this.getActiveRoomTokenHash(activeSockets);

    // 3. POST /api/room/:roomId/panic — Authenticated REST Panic Reset fallback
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

    if (existingTokenHash && !constantTimeEqual(existingTokenHash, tokenHash)) {
      return new Response("Invalid room token", { status: 401 });
    }

    const clientId = sanitizeClientId(url.searchParams.get("cid")) || crypto.randomUUID().slice(0, 12);
    if (this.kickedClients.has(clientId)) {
      return new Response("Removed from squad by leader", { status: 403 });
    }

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
      return new Response("Squad room is full (6/6 max)", { status: 403 });
    }

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    const roleParam = url.searchParams.get("role")?.toUpperCase();
    const isLeader = activeCount === 0 || (roleParam === "LEADER" && !this.hasActiveLeader(activeSockets));
    const displayName = sanitizeLabel(url.searchParams.get("name"), `Teammate ${activeCount + 1}`);

    const initialAttachment: MemberAttachment = {
      memberId: crypto.randomUUID().slice(0, 8),
      clientId,
      roomTokenHash: existingTokenHash ?? tokenHash,
      displayName,
      role: isLeader ? "LEADER" : "MEMBER",
      accentColorHex: sanitizeHex(url.searchParams.get("color")),
      pings: {},
      blockedCodes: [],
      preferredCodes: [],
      joinedAtUtc: new Date().toISOString(),
      rateWindowStartMs: Date.now(),
      rateWindowCount: 0,
      roomManifest: isLeader
        ? {
            roomToken: providedToken,
            dbVersion: "",
            blockedCodes: [],
            preferredCodes: [],
            lockMode: 0,
            animalChoices: [],
            allowPublic: false,
            leaderName: displayName,
          }
        : undefined,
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
        const cleanName = sanitizeLabel(packet.displayName, rateUpdated.displayName);
        const cleanCodes = sanitizeCodes(packet.blockedCodes) ?? rateUpdated.blockedCodes;
        const cleanPreferred = sanitizeCodes(packet.preferredCodes) ?? rateUpdated.preferredCodes ?? [];
        const cleanDbVer =
          typeof packet.dbVersion === "string"
            ? packet.dbVersion.slice(0, 32)
            : rateUpdated.roomManifest?.dbVersion ?? "";
        const cleanDiscordId = sanitizeSnowflake(packet.discordUserId) ?? rateUpdated.discordUserId;

        let updatedManifest = rateUpdated.roomManifest;
        if (updatedManifest) {
          updatedManifest = {
            ...updatedManifest,
            leaderName: cleanName,
            dbVersion: cleanDbVer,
            blockedCodes: cleanCodes,
            preferredCodes: cleanPreferred,
            lockMode: typeof packet.lockMode === "number" ? packet.lockMode : updatedManifest.lockMode,
            lockSalt: typeof packet.lockSalt === "string" ? packet.lockSalt.slice(0, 32) : updatedManifest.lockSalt,
            lockHash: typeof packet.lockHash === "string" ? packet.lockHash.slice(0, 32) : updatedManifest.lockHash,
            animalChoices: sanitizeAnimalChoices(packet.animalChoices) ?? updatedManifest.animalChoices,
            allowPublic: typeof packet.allowPublic === "boolean" ? packet.allowPublic : updatedManifest.allowPublic,
          };
        }

        const updated: MemberAttachment = {
          ...rateUpdated,
          displayName: cleanName,
          discordUserId: cleanDiscordId,
          accentColorHex: sanitizeHex(packet.accentColorHex ?? rateUpdated.accentColorHex),
          avatarUrl: sanitizeAvatarUrl(packet.avatarUrl) ?? rateUpdated.avatarUrl,
          pings: sanitizePings(packet.pings) ?? rateUpdated.pings,
          blockedCodes: cleanCodes,
          preferredCodes: cleanPreferred,
          roomManifest: updatedManifest,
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
        const cleanPreferred = sanitizeCodes(packet.preferredCodes) ?? [];
        const cleanDbVer = typeof packet.dbVersion === "string" ? packet.dbVersion.slice(0, 32) : "";
        const updatedManifest = rateUpdated.roomManifest
          ? { ...rateUpdated.roomManifest, blockedCodes: cleanCodes, preferredCodes: cleanPreferred, dbVersion: cleanDbVer || rateUpdated.roomManifest.dbVersion }
          : undefined;

        ws.serializeAttachment({ ...rateUpdated, blockedCodes: cleanCodes, preferredCodes: cleanPreferred, roomManifest: updatedManifest });
        this.broadcastJson(
          {
            type: "rules_sync",
            from: rateUpdated.displayName,
            blockedCodes: cleanCodes,
            preferredCodes: cleanPreferred,
            dbVersion: cleanDbVer,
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

      case "update_auth": {
        if (rateUpdated.role !== "LEADER" || !rateUpdated.roomManifest) {
          ws.send(JSON.stringify({ type: "error", message: "Only the Squad Leader can change squad lock settings." }));
          return;
        }

        const nextMode = typeof packet.lockMode === "number" ? packet.lockMode : 0;
        const nextManifest: RoomManifest = {
          ...rateUpdated.roomManifest,
          lockMode: nextMode,
          lockSalt: nextMode === 0 ? undefined : (typeof packet.lockSalt === "string" ? packet.lockSalt.slice(0, 32) : undefined),
          lockHash: nextMode === 0 ? undefined : (typeof packet.lockHash === "string" ? packet.lockHash.slice(0, 32) : undefined),
          animalChoices: nextMode === 2 ? (sanitizeAnimalChoices(packet.animalChoices) ?? []) : [],
          allowPublic: typeof packet.allowPublic === "boolean" ? packet.allowPublic : rateUpdated.roomManifest.allowPublic,
        };

        ws.serializeAttachment({ ...rateUpdated, roomManifest: nextManifest });
        this.unlockFailures.clear();

        this.broadcastJson({
          type: "auth_updated",
          lockMode: nextManifest.lockMode,
          allowPublic: nextManifest.allowPublic,
          by: rateUpdated.displayName,
          timestampUtc: new Date().toISOString(),
        });
        break;
      }

      case "disband": {
        if (rateUpdated.role !== "LEADER") {
          ws.send(JSON.stringify({ type: "error", message: "Only the Squad Leader can disband the squad." }));
          return;
        }

        this.broadcastJson(
          {
            type: "disbanded",
            by: rateUpdated.displayName,
            timestampUtc: new Date().toISOString(),
          },
          ws
        );

        for (const sock of this.ctx.getWebSockets()) {
          try {
            sock.close(4000, "Squad disbanded by leader");
          } catch {}
        }
        this.unlockFailures.clear();
        this.kickedClients.clear();
        break;
      }

      case "kick": {
        if (rateUpdated.role !== "LEADER") {
          ws.send(JSON.stringify({ type: "error", message: "Only the Squad Leader can remove members." }));
          return;
        }

        const targetCid = sanitizeClientId(packet.targetClientId);
        if (!targetCid || targetCid === rateUpdated.clientId) return;

        this.kickedClients.add(targetCid);
        for (const sock of this.ctx.getWebSockets()) {
          const att = sock.deserializeAttachment() as MemberAttachment | null;
          if (att && att.clientId === targetCid) {
            try {
              sock.send(JSON.stringify({ type: "kicked", by: rateUpdated.displayName }));
              sock.close(4001, "Removed by squad leader");
            } catch {}
            this.broadcastRoster(sock);
            return;
          }
        }
        break;
      }

      case "promote": {
        if (rateUpdated.role !== "LEADER" || !rateUpdated.roomManifest) {
          ws.send(JSON.stringify({ type: "error", message: "Only the Squad Leader can transfer leadership." }));
          return;
        }

        const targetCid = sanitizeClientId(packet.targetClientId);
        if (!targetCid || targetCid === rateUpdated.clientId) return;

        for (const sock of this.ctx.getWebSockets()) {
          const att = sock.deserializeAttachment() as MemberAttachment | null;
          if (att && att.clientId === targetCid) {
            const transferredManifest: RoomManifest = {
              ...rateUpdated.roomManifest,
              leaderName: att.displayName,
            };

            sock.serializeAttachment({
              ...att,
              role: "LEADER",
              roomManifest: transferredManifest,
            });
            ws.serializeAttachment({
              ...rateUpdated,
              role: "MEMBER",
              roomManifest: undefined,
            });

            this.broadcastJson({
              type: "leader_changed",
              newLeaderClientId: att.clientId,
              newLeaderName: att.displayName,
              previousLeaderName: rateUpdated.displayName,
              timestampUtc: new Date().toISOString(),
            });
            this.broadcastRoster();
            return;
          }
        }
        break;
      }
    }
  }

  async webSocketClose(ws: WebSocket, code: number, reason: string): Promise<void> {
    this.transferLeadershipIfNeeded(ws);
    try {
      ws.close(code, reason);
    } catch {}
    this.broadcastRoster(ws);
  }

  async webSocketError(ws: WebSocket): Promise<void> {
    this.transferLeadershipIfNeeded(ws);
    try {
      ws.close(1011, "Socket error");
    } catch {}
    this.broadcastRoster(ws);
  }

  private transferLeadershipIfNeeded(departing: WebSocket): void {
    const departingAtt = departing.deserializeAttachment() as MemberAttachment | null;
    if (!departingAtt || departingAtt.role !== "LEADER" || !departingAtt.roomManifest) return;

    for (const sock of this.ctx.getWebSockets()) {
      if (sock === departing) continue;
      const nextAtt = sock.deserializeAttachment() as MemberAttachment | null;
      if (nextAtt) {
        sock.serializeAttachment({
          ...nextAtt,
          role: "LEADER",
          roomManifest: {
            ...departingAtt.roomManifest,
            leaderName: nextAtt.displayName,
          },
        });
        return;
      }
    }
  }

  private hasActiveLeader(sockets: WebSocket[]): boolean {
    return sockets.some((s) => (s.deserializeAttachment() as MemberAttachment | null)?.role === "LEADER");
  }

  private getActiveRoomTokenHash(sockets: WebSocket[]): string | null {
    for (const sock of sockets) {
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (att?.roomTokenHash) return att.roomTokenHash;
    }
    return null;
  }

  private getActiveManifest(sockets: WebSocket[]): RoomManifest | null {
    for (const sock of sockets) {
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (att?.roomManifest) return att.roomManifest;
    }
    return null;
  }

  private broadcastRoster(exclude?: WebSocket): void {
    const publicMembers: Array<
      Omit<MemberAttachment, "roomTokenHash" | "rateWindowStartMs" | "rateWindowCount" | "roomManifest">
    > = [];
    const ruleSets = new Set<string>();

    for (const sock of this.ctx.getWebSockets()) {
      if (sock === exclude) continue;
      const att = sock.deserializeAttachment() as MemberAttachment | null;
      if (!att) continue;

      ruleSets.add([...att.blockedCodes].sort().join(","));

      publicMembers.push({
        memberId: att.memberId,
        clientId: att.clientId,
        discordUserId: att.discordUserId,
        displayName: att.displayName,
        role: att.role,
        accentColorHex: att.accentColorHex,
        avatarUrl: att.avatarUrl,
        pings: att.pings,
        blockedCodes: att.blockedCodes,
        preferredCodes: att.preferredCodes ?? [],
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

async function computeLockHash(salt: string, secret: string): Promise<string> {
  const normalized = `${salt.trim().toUpperCase()}:${secret.trim().toLowerCase()}`;
  return (await sha256Hex(normalized)).slice(0, 16).toUpperCase();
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

function sanitizeSnowflake(raw: string | null | undefined): string | undefined {
  if (!raw) return undefined;
  const clean = raw.trim();
  return /^\d{17,22}$/.test(clean) ? clean : undefined;
}

function sanitizeAnimalChoices(raw: string[] | undefined): string[] | null {
  if (!Array.isArray(raw)) return null;
  return raw
    .filter((c) => typeof c === "string" && /^[a-z0-9_-]{2,20}$/i.test(c))
    .map((c) => c.toLowerCase())
    .slice(0, 8);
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