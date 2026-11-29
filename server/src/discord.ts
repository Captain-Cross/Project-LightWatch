// File: Project-LightWatch-App/server/src/discord.ts
// Purpose: Discord HTTP Interactions handler for LightWatch-Beta (LWDB).
//          Uses native Web Crypto Ed25519 signature verification, defaults every reply to
//          Ephemeral (flags: 64) to block web discoverability/indexing, and issues stateless
//          10-minute HMAC-SHA256 /lw bind codes (zero persistent Discord user database).

export interface DiscordEnv {
  DISCORD_APP_ID: string;
  DISCORD_PUBLIC_KEY: string;
  DISCORD_BOT_TOKEN: string;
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

const EPHEMERAL_FLAG = 64;
const BIND_TTL_SECONDS = 600; // 10 minutes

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

    switch (subName) {
      case "bind":
        return handleBindCommand(user, interaction.member?.nick, env);

      case "squad":
        return handleSquadShareCommand(sub?.options ?? [], user);

      case "status":
        return ephemeralReply(
          "**Project LightWatch Relay — Online**\n" +
            "• Party sync runs over hibernating Cloudflare Edge WebSockets.\n" +
            "• Zero match history, zero chat reading, and zero permanent user logs.\n" +
            "• Emergency Panic Reset in-game: `RCtrl + RAlt + Left Arrow`."
        );

      default:
        return ephemeralReply(
          "**LightWatch Commands (Private by Default)**\n" +
            "• `/lw bind` — Generate a 10-minute code to link your Discord name & avatar in LightWatch (zero OAuth).\n" +
            "• `/lw squad code:<LW1-...>` — Format a clean party invite card (private by default; add `public: true` to post to channel).\n" +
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
  const sig = await signHmacShort(b64, env.DISCORD_BOT_TOKEN);
  const bindCode = `LW-BIND-${b64}-${sig}`;

  return ephemeralReply(
    "**Your 1-Time LightWatch Link Code** *(expires in 10 minutes — only you can see this)*\n" +
      `\`\`\`\n${bindCode}\n\`\`\`\n` +
      "Open **LightWatch → Discord tab**, paste the code above, and click **Link Discord**.\n" +
      "*No email, OAuth token, or permanent server record is stored.*"
  );
}

function handleSquadShareCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined
): Response {
  const code = String(options.find((o) => o.name === "code")?.value ?? "").trim();
  const postPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);

  if (!code.startsWith("LW1-") && !code.startsWith("lightwatch://sync/v1/")) {
    return ephemeralReply("Please provide a valid `LW1-...` party code generated in LightWatch → Invite.");
  }

  const hostName = user?.global_name || user?.username || "Squad Leader";
  const cleanCode = code.startsWith("lightwatch://sync/v1/")
    ? code.slice("lightwatch://sync/v1/".length)
    : code;

  const content =
    `### LightWatch Party Invite • Hosted by **${hostName}**\n` +
    `Paste this code into **LightWatch → Invite → Join a Friend's Party**:\n` +
    `\`\`\`\n${cleanCode}\n\`\`\`\n` +
    `Direct Link: \`lightwatch://sync/v1/${cleanCode}\``;

  return Response.json({
    type: 4,
    data: {
      content,
      flags: postPublic ? 0 : EPHEMERAL_FLAG,
    },
  });
}

export async function handleBindRedeem(
  request: Request,
  env: DiscordEnv
): Promise<Response> {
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
  const expectedSig = await signHmacShort(b64, env.DISCORD_BOT_TOKEN);

  if (providedSig !== expectedSig) {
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
    new TextEncoder().encode(secret || "dev-fallback-secret"),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"]
  );
  const sigBuf = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(data));
  return toBase64Url(new Uint8Array(sigBuf)).slice(0, 16);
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