// File: Project-LightWatch-App/server/src/discord.ts
// Purpose: Hardened Discord HTTP Interactions handler for LightWatch-Beta (LWDB).
//          - Native Web Crypto Ed25519 signature verification
//          - Dedicated BIND_HMAC_SECRET (fail-closed) + constant-time signature verify
//          - Ephemeral (flags: 64) default replies across all commands
//          - Edge LW1- checksum/payload decoding & AllowPublicPartyLinkOnRequest enforcement
//          - Full /lw command suite: bind, squad, rules, recap, status, help

export interface DiscordEnv {
  DISCORD_APP_ID: string;
  DISCORD_PUBLIC_KEY: string;
  DISCORD_BOT_TOKEN: string;
  BIND_HMAC_SECRET?: string;
}

interface DiscordInteraction {
  type: number;
  data?: {
    name?: string;
    options?: Array<{
      name: string;
      type: number;
      value?: string | boolean | number;
      options?: Array<{ name: string; value?: string | boolean | number }>;
    }>;
  };
  member?: { user?: DiscordUser; nick?: string | null };
  user?: DiscordUser;
}

interface DiscordUser {
  id: string;
  username: string;
  global_name?: string | null;
  avatar?: string | null;
}

interface DecodedLwInvite {
  valid: boolean;
  cleanCode: string;
  roomId: string;
  dbVersion: string;
  blocked: string[];
  lockMode: number;
  allowPublic: boolean;
  error?: string;
}

const EPHEMERAL_FLAG = 64;
const BIND_TTL_SECONDS = 600; // 10 minutes

const DATACENTER_NAMES: Record<string, string> = {
  gsg1: "Singapore",
  gtk1: "Tokyo",
  icn1: "Seoul",
  tpe1: "Taipei",
  syd2: "Sydney",
  mes1: "Bahrain",
  gmec2: "Dammam",
  ams1: "Amsterdam",
  cdg1: "Paris",
  gew2: "Frankfurt",
  gen1: "Hamina",
  ord1: "Chicago",
  lax1: "Los Angeles",
  gbr1: "Sao Paulo",
};

export async function handleDiscordInteraction(
  request: Request,
  env: DiscordEnv
): Promise<Response> {
  const signature = request.headers.get("X-Signature-Ed25519");
  const timestamp = request.headers.get("X-Signature-Timestamp");
  const rawBody = await request.text();

  if (!signature || !timestamp || !env.DISCORD_PUBLIC_KEY) {
    return new Response("Missing signature headers", { status: 401 });
  }

  const valid = await verifyDiscordSignature(
    env.DISCORD_PUBLIC_KEY,
    signature,
    timestamp,
    rawBody
  );
  if (!valid) {
    return new Response("Invalid Discord signature", { status: 401 });
  }

  const interaction = JSON.parse(rawBody) as DiscordInteraction;

  // Type 1: Discord Endpoint Verification PING
  if (interaction.type === 1) {
    return Response.json({ type: 1 });
  }

  // Type 2: Slash Command (/lw <subcommand>)
  if (interaction.type === 2 && interaction.data?.name === "lw") {
    const sub = interaction.data.options?.[0];
    const subName = sub?.name ?? "help";
    const user = interaction.member?.user ?? interaction.user;
    const opts = sub?.options ?? [];

    switch (subName) {
      case "bind":
        return handleBindCommand(user, interaction.member?.nick, env);

      case "squad":
        return handleSquadShareCommand(opts, user);

      case "rules":
        return handleRulesCommand(opts, user);

      case "recap":
        return handleRecapCommand(opts, user);

      case "status":
        return ephemeralReply(
          "**Project LightWatch Sync Server (LWS) & Bot (LWDB) — Online**\n" +
            "• Party sync runs over token-authenticated, hibernating Cloudflare Edge WebSockets.\n" +
            "• Zero match history, zero chat reading, and zero permanent user logs.\n" +
            "• Emergency Panic Reset in-game: `RCtrl + RAlt + Left Arrow`."
        );

      default:
        return ephemeralReply(
          "**Project LightWatch Commands (Private by Default)**\n" +
            "• `/lw bind` — Generate a 10-minute code to link your Discord name & avatar in LightWatch (zero OAuth).\n" +
            "• `/lw squad code:<LW1-...>` — Validate & format a party invite card (honors leader's Public Link setting).\n" +
            "• `/lw rules code:<LW1-...>` — Inspect active server filters in an invite code.\n" +
            "• `/lw recap` — Format a clean session recap card (private preview by default; add `public: true` to post).\n" +
            "• `/lw status` — Check relay status & privacy guarantees."
        );
    }
  }

  return ephemeralReply("Unknown command. Try `/lw help`.");
}

async function handleBindCommand(
  user: DiscordUser | undefined,
  nick: string | null | undefined,
  env: DiscordEnv
): Promise<Response> {
  if (!env.BIND_HMAC_SECRET || env.BIND_HMAC_SECRET.trim().length < 16) {
    return ephemeralReply("LWDB bind signing key is not configured yet. Ask the maintainer to set `BIND_HMAC_SECRET`.");
  }

  if (!user) {
    return ephemeralReply("Could not read your Discord profile. Please try again.");
  }

  const callsign = (nick || user.global_name || user.username).slice(0, 32);
  const avatarUrl = user.avatar
    ? `https://cdn.discordapp.com/avatars/${user.id}/${user.avatar}.png?size=128`
    : "";

  const payload = {
    u: callsign,
    a: avatarUrl,
    exp: Math.floor(Date.now() / 1000) + BIND_TTL_SECONDS,
  };

  const b64 = toBase64Url(new TextEncoder().encode(JSON.stringify(payload)));
  const sig = await signHmacShort(b64, env.BIND_HMAC_SECRET);
  const bindCode = `LW-BIND-${b64}-${sig}`;

  return ephemeralReply(
    "**Your 1-Time LightWatch Link Code** *(expires in 10 minutes — only you can see this)*\n" +
      `\`\`\`\n${bindCode}\n\`\`\`\n` +
      "Open **LightWatch → Discord tab**, paste the code above, and click **Link Discord**.\n" +
      "*No email, OAuth token, or permanent server record is stored.*"
  );
}

async function handleSquadShareCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined
): Promise<Response> {
  const rawCode = String(options.find((o) => o.name === "code")?.value ?? "").trim();
  const wantsPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);

  const decoded = await inspectLwInviteCode(rawCode);
  if (!decoded.valid) {
    return ephemeralReply(`Invalid party code: ${decoded.error ?? "Expected an LW1-... code from LightWatch → Invite."}`);
  }

  // Enforce the leader's AllowPublicPartyLinkOnRequest privacy toggle
  if (wantsPublic && !decoded.allowPublic) {
    return ephemeralReply(
      "**Public channel posting is disabled for this party code.**\n" +
        "The Party Leader kept *Allow Public Party Link* OFF in **LightWatch → Invite**.\n" +
        "Share the code privately via DM, or ask the leader to re-create the invite with Public Link enabled."
    );
  }

  const hostName = user?.global_name || user?.username || "Squad Leader";
  const lockLabel =
    decoded.lockMode === 1
      ? "Passcode Locked"
      : decoded.lockMode === 2
        ? "Animal Picture Lock"
        : "Open Room";

  const rulesSummary = formatServerSummary(decoded.blocked);

  const content =
    `### LightWatch Party Invite • Hosted by **${hostName}**\n` +
    `**Room:** \`${decoded.roomId}\` • **Access:** ${lockLabel} • **DB:** \`${decoded.dbVersion || "seed"}\`\n` +
    `**Routing:** ${rulesSummary}\n` +
    `Paste this code into **LightWatch → Invite → Join a Friend's Party**:\n` +
    `\`\`\`\n${decoded.cleanCode}\n\`\`\`\n` +
    `Direct Link: \`lightwatch://sync/v1/${decoded.cleanCode}\``;

  return Response.json({
    type: 4,
    data: {
      content,
      flags: wantsPublic ? 0 : EPHEMERAL_FLAG,
    },
  });
}

async function handleRulesCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined
): Promise<Response> {
  const rawCode = String(options.find((o) => o.name === "code")?.value ?? "").trim();
  const wantsPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);

  const decoded = await inspectLwInviteCode(rawCode);
  if (!decoded.valid) {
    return ephemeralReply(`Could not decode rules: ${decoded.error ?? "Paste a valid LW1-... code."}`);
  }

  if (wantsPublic && !decoded.allowPublic) {
    return ephemeralReply("This invite code has public posting disabled. Showing your rules privately instead:\n\n" + buildRulesCard(decoded, user));
  }

  return Response.json({
    type: 4,
    data: {
      content: buildRulesCard(decoded, user),
      flags: wantsPublic ? 0 : EPHEMERAL_FLAG,
    },
  });
}

function buildRulesCard(decoded: DecodedLwInvite, user: DiscordUser | undefined): string {
  const author = user?.global_name || user?.username || "Agent";
  const allCodes = Object.keys(DATACENTER_NAMES);
  const blockedSet = new Set(decoded.blocked.map((c) => c.toLowerCase()));
  const openCities = allCodes
    .filter((c) => !blockedSet.has(c))
    .map((c) => `${DATACENTER_NAMES[c]} (\`${c.toUpperCase()}\`)`);
  const blockedCities = decoded.blocked
    .map((c) => `${DATACENTER_NAMES[c.toLowerCase()] ?? c.toUpperCase()} (\`${c.toUpperCase()}\`)`);

  return (
    `### LightWatch Server Rules • Shared by **${author}**\n` +
    `**Room:** \`${decoded.roomId}\` • **DB:** \`${decoded.dbVersion || "seed"}\`\n` +
    `**Open (${openCities.length}):** ${openCities.length > 0 ? openCities.join(", ") : "None"}\n` +
    `**Blocked (${blockedCities.length}):** ${blockedCities.length > 0 ? blockedCities.join(", ") : "None (Passive Mode)"}`
  );
}

function handleRecapCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined
): Response {
  const server = String(options.find((o) => o.name === "server")?.value ?? "").trim();
  const games = Number(options.find((o) => o.name === "games")?.value ?? 0);
  const mode = String(options.find((o) => o.name === "mode")?.value ?? "Competitive").trim();
  const notes = String(options.find((o) => o.name === "notes")?.value ?? "").trim().slice(0, 300);
  const wantsPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);

  const player = user?.global_name || user?.username || "Agent";
  const codeLower = server.toLowerCase();
  const serverLabel = DATACENTER_NAMES[codeLower]
    ? `${DATACENTER_NAMES[codeLower]} (\`${codeLower.toUpperCase()}\`)`
    : server.slice(0, 40) || "Unspecified";

  const lines = [
    `### LightWatch Session Recap • **${player}**`,
    `**Primary Server:** ${serverLabel} • **Mode:** ${mode.slice(0, 24)}`,
  ];
  if (games > 0) lines.push(`**Matches Played:** ${Math.min(Math.round(games), 200)}`);
  if (notes) lines.push(`**Notes:** ${notes}`);
  lines.push("*Tip: For full match-by-match logs, click **Copy for Discord** in LightWatch → Matches.*");

  return Response.json({
    type: 4,
    data: {
      content: lines.join("\n"),
      flags: wantsPublic ? 0 : EPHEMERAL_FLAG,
    },
  });
}

export async function handleBindRedeem(
  request: Request,
  env: DiscordEnv
): Promise<Response> {
  if (!env.BIND_HMAC_SECRET || env.BIND_HMAC_SECRET.trim().length < 16) {
    return Response.json(
      { bound: false, message: "Server bind signing key is not configured." },
      { status: 500 }
    );
  }

  const body = (await request.json().catch(() => ({}))) as { code?: string };
  const raw = (body.code ?? "").trim();

  if (!raw.startsWith("LW-BIND-")) {
    return Response.json(
      { bound: false, message: "Bind code must start with LW-BIND-." },
      { status: 400 }
    );
  }

  const rest = raw.slice("LW-BIND-".length);
  const lastDash = rest.lastIndexOf("-");
  if (lastDash <= 0) {
    return Response.json({ bound: false, message: "Malformed bind code." }, { status: 400 });
  }

  const b64 = rest.slice(0, lastDash);
  const providedSig = rest.slice(lastDash + 1);
  const expectedSig = await signHmacShort(b64, env.BIND_HMAC_SECRET);

  if (!constantTimeEqual(providedSig, expectedSig)) {
    return Response.json(
      { bound: false, message: "Invalid or tampered bind code." },
      { status: 401 }
    );
  }

  try {
    const decoded = JSON.parse(new TextDecoder().decode(fromBase64Url(b64))) as {
      u: string;
      a?: string;
      exp: number;
    };

    if (Math.floor(Date.now() / 1000) > decoded.exp) {
      return Response.json(
        { bound: false, message: "Bind code expired. Run /lw bind in Discord for a fresh one." },
        { status: 410 }
      );
    }

    return Response.json({
      bound: true,
      callsign: decoded.u,
      avatarUrl: decoded.a || null,
      message: `Linked as ${decoded.u} (zero-OAuth).`,
    });
  } catch {
    return Response.json({ bound: false, message: "Could not decode bind payload." }, { status: 400 });
  }
}

async function inspectLwInviteCode(rawInput: string): Promise<DecodedLwInvite> {
  const cleanCode = rawInput.startsWith("lightwatch://sync/v1/")
    ? rawInput.slice("lightwatch://sync/v1/".length).trim()
    : rawInput.trim();

  if (!cleanCode.startsWith("LW1-")) {
    return { valid: false, cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Code must start with LW1-." };
  }

  const body = cleanCode.slice(4);
  const lastDash = body.lastIndexOf("-");
  if (lastDash <= 0) {
    return { valid: false, cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Missing checksum." };
  }

  const b64 = body.slice(0, lastDash);
  const providedCheck = body.slice(lastDash + 1).toUpperCase();
  const expectedCheck = (await sha256Hex(b64)).slice(0, 4).toUpperCase();

  if (!constantTimeEqual(providedCheck, expectedCheck)) {
    return { valid: false, cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Checksum mismatch — code is truncated or altered." };
  }

  try {
    const parsed = JSON.parse(new TextDecoder().decode(fromBase64Url(b64))) as {
      r?: string;
      db?: string;
      b?: string[];
      lm?: number;
      pub?: boolean;
    };

    if (!parsed.r) {
      return { valid: false, cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Missing room ID." };
    }

    return {
      valid: true,
      cleanCode,
      roomId: parsed.r,
      dbVersion: parsed.db ?? "",
      blocked: Array.isArray(parsed.b) ? parsed.b : [],
      lockMode: typeof parsed.lm === "number" ? parsed.lm : 0,
      allowPublic: Boolean(parsed.pub),
    };
  } catch {
    return { valid: false, cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Corrupted invite payload." };
  }
}

function formatServerSummary(blockedCodes: string[]): string {
  if (blockedCodes.length === 0) return "Passive (all servers open)";
  const blockedSet = new Set(blockedCodes.map((c) => c.toLowerCase()));
  const open = Object.entries(DATACENTER_NAMES)
    .filter(([code]) => !blockedSet.has(code))
    .map(([, city]) => city);

  if (open.length > 0 && open.length <= 4) {
    return `Targeting ${open.join(", ")} (${blockedCodes.length} server(s) filtered)`;
  }
  return `${blockedCodes.length} server(s) filtered`;
}

function ephemeralReply(content: string): Response {
  return Response.json({
    type: 4,
    data: {
      content,
      flags: EPHEMERAL_FLAG,
    },
  });
}

async function verifyDiscordSignature(
  publicKeyHex: string,
  signatureHex: string,
  timestamp: string,
  body: string
): Promise<boolean> {
  try {
    const key = await crypto.subtle.importKey(
      "raw",
      hexToBytes(publicKeyHex),
      { name: "Ed25519" },
      false,
      ["verify"]
    );
    const message = new TextEncoder().encode(timestamp + body);
    return await crypto.subtle.verify("Ed25519", key, hexToBytes(signatureHex), message);
  } catch {
    return false;
  }
}

async function signHmacShort(data: string, secret: string): Promise<string> {
  const key = await crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(secret),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"]
  );
  const sigBuf = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(data));
  return toBase64Url(new Uint8Array(sigBuf)).slice(0, 16);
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

function hexToBytes(hex: string): Uint8Array {
  const bytes = new Uint8Array(hex.length / 2);
  for (let i = 0; i < bytes.length; i++) {
    bytes[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return bytes;
}

function toBase64Url(bytes: Uint8Array): string {
  let bin = "";
  for (const b of bytes) bin += String.fromCharCode(b);
  return btoa(bin).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function fromBase64Url(b64Url: string): Uint8Array {
  let b64 = b64Url.replace(/-/g, "+").replace(/_/g, "/");
  while (b64.length % 4 !== 0) b64 += "=";
  const bin = atob(b64);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return bytes;
}