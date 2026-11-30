// File: Project-LightWatch-App/server/src/discord.ts
// Purpose: Hardened Discord HTTP Interactions handler & Desktop Share API for LWDB.
//          - Hex-encoded HMAC-SHA256 (zero hyphen-split bugs) + constant-time verify
//          - Color-psychology Embeds + Blurple Refresh button + 1-click /open# Link Buttons
//          - /lw squad VC chat share & direct friend DMs (friend1..5)

export interface DiscordEnv {
  DISCORD_APP_ID: string;
  DISCORD_PUBLIC_KEY: string;
  DISCORD_BOT_TOKEN: string;
  BIND_HMAC_SECRET?: string;
}

interface DiscordInteraction {
  type: number;
  guild_id?: string;
  channel_id?: string;
  data?: {
    name?: string;
    custom_id?: string;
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
  isShortCode: boolean;
  cleanCode: string;
  displayCode: string;
  roomId: string;
  dbVersion: string;
  blocked: string[];
  lockMode: number;
  allowPublic: boolean;
  error?: string;
}

const EPHEMERAL_FLAG = 64;
const BIND_TTL_SECONDS = 600;
const DISCORD_MAX_BUTTON_URL_LEN = 512;
const GITHUB_REPO_URL = "https://github.com/Captain-Cross/Project-LightWatch";
const GITHUB_RELEASES_URL = "https://github.com/Captain-Cross/Project-LightWatch/releases";

// UX Color Psychology Palette
const COLOR_CYAN = 0x28c8ff;    // Trust / Sync / Link
const COLOR_GREEN = 0x22c55e;   // Go / Join / Active Party
const COLOR_GOLD = 0xd9b35f;    // Verified Status / Rules
const COLOR_BLURPLE = 0x5865f2; // Community Recap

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
  if (interaction.type === 1) {
    return Response.json({ type: 1 });
  }

  const workerOrigin = new URL(request.url).origin;
  const user = interaction.member?.user ?? interaction.user;

  // Type 3: Interactive Colored Button Clicks (e.g. Blurple "Refresh Code" button)
  if (interaction.type === 3 && interaction.data?.custom_id === "lw_bind_refresh") {
    return handleBindCommand(user, interaction.member?.nick, interaction.guild_id, env, workerOrigin, true);
  }

  // Type 2: Slash Command (/lw <subcommand>)
  if (interaction.type === 2 && interaction.data?.name === "lw") {
    const sub = interaction.data.options?.[0];
    const subName = sub?.name ?? "help";
    const opts = sub?.options ?? [];

    switch (subName) {
      case "bind":
        return handleBindCommand(user, interaction.member?.nick, interaction.guild_id, env, workerOrigin, false);

      case "squad":
        return handleSquadShareCommand(opts, user, interaction.member?.nick, interaction.guild_id, env, workerOrigin);

      case "rules":
        return handleRulesCommand(opts, user);

      case "recap":
        return handleRecapCommand(opts, user);

      case "status":
        return Response.json({
          type: 4,
          data: {
            flags: EPHEMERAL_FLAG,
            embeds: [
              {
                title: "Project LightWatch Sync Server (LWS) & Bot (LWDB)",
                color: COLOR_GOLD,
                description:
                  "• **Status:** Online (Cloudflare Edge WebSockets)\n" +
                  "• **Privacy:** Ephemeral-only — zero match history, zero chat reading, zero permanent user logs.\n" +
                  "• **Emergency Panic Reset:** `RCtrl + RAlt + Left Arrow`",
              },
            ],
          },
        });

      default:
        return Response.json({
          type: 4,
          data: {
            flags: EPHEMERAL_FLAG,
            embeds: [
              {
                title: "Project LightWatch Commands (Private by Default)",
                color: COLOR_CYAN,
                description:
                  "• `/lw bind` — 1-click Auto-Link your Discord profile to LightWatch (zero OAuth).\n" +
                  "• `/lw squad code:<K7M-9P2>` — Share a party invite to your active Voice Channel or DM specific friends.\n" +
                  "• `/lw rules code:<LW1-...>` — Inspect active server filters in an invite code.\n" +
                  "• `/lw recap` — Format a clean session recap card.\n" +
                  "• `/lw status` — Check relay status & privacy guarantees.",
              },
            ],
          },
        });
    }
  }

  return ephemeralReply("Unknown command. Try `/lw help`.");
}

async function handleBindCommand(
  user: DiscordUser | undefined,
  nick: string | null | undefined,
  guildId: string | undefined,
  env: DiscordEnv,
  workerOrigin: string,
  isUpdateMessage: boolean
): Promise<Response> {
  if (!env.BIND_HMAC_SECRET || env.BIND_HMAC_SECRET.trim().length < 16) {
    return ephemeralReply("LWDB bind signing key is not configured yet. Ask the maintainer to set `BIND_HMAC_SECRET`.");
  }

  if (!user) {
    return ephemeralReply("Could not read your Discord profile. Please try again.");
  }

  const callsign = (nick || user.global_name || user.username).slice(0, 32);
  const payload = {
    u: callsign,
    un: user.username.slice(0, 32),
    uid: user.id,
    gid: guildId || "",
    ah: user.avatar || "",
    exp: Math.floor(Date.now() / 1000) + BIND_TTL_SECONDS,
  };

  const b64 = toBase64Url(new TextEncoder().encode(JSON.stringify(payload)));
  const sig = await signHmacHex(b64, env.BIND_HMAC_SECRET);
  const bindCode = `LW-BIND-${b64}-${sig}`;

  const openUrl = `${workerOrigin}/open#bind=${encodeURIComponent(bindCode)}`;
  const rowButtons: unknown[] = [];

  if (openUrl.length <= DISCORD_MAX_BUTTON_URL_LEN) {
    rowButtons.push({
      type: 2,
      style: 5, // External URL Link Button (Discord requires style 5 for URLs)
      label: "⚡ Auto-Link in LightWatch / Copy Code",
      url: openUrl,
    });
  }

  // Interactive Blurple button (style 1) — mints a fresh 10-min code in place
  rowButtons.push({
    type: 2,
    style: 1,
    custom_id: "lw_bind_refresh",
    label: "🔄 Refresh Code",
  });

  return Response.json({
    type: isUpdateMessage ? 7 : 4,
    data: {
      flags: EPHEMERAL_FLAG,
      embeds: [
        {
          title: "1-Time LightWatch Link Code",
          color: COLOR_CYAN,
          description:
            `\`\`\`\n${bindCode}\n\`\`\`\n` +
            "Click **⚡ Auto-Link in LightWatch** below to bind automatically, or paste manually in **LightWatch → Discord**.",
          footer: {
            text: "Expires in 10 minutes • Only you can see this • Zero OAuth, zero server logs",
          },
        },
      ],
      components: [{ type: 1, components: rowButtons }],
    },
  });
}

async function handleSquadShareCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined,
  nick: string | null | undefined,
  guildId: string | undefined,
  env: DiscordEnv,
  workerOrigin: string
): Promise<Response> {
  const rawCode = String(options.find((o) => o.name === "code")?.value ?? "").trim();
  const wantsPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);
  const shareToVc = Boolean(options.find((o) => o.name === "voice_channel")?.value ?? false);

  const friendIds = ["friend1", "friend2", "friend3", "friend4", "friend5"]
    .map((k) => String(options.find((o) => o.name === k)?.value ?? "").trim())
    .filter((id) => /^\d{17,22}$/.test(id) && id !== user?.id);

  const decoded = await inspectLwInviteCode(rawCode);
  if (!decoded.valid) {
    return ephemeralReply(`Invalid party code: ${decoded.error ?? "Use a 6-char code like K7M-9P2 or an LW1-... code."}`);
  }

  if (wantsPublic && !decoded.isShortCode && !decoded.allowPublic) {
    return ephemeralReply(
      "**Public channel posting is disabled for this party code.**\n" +
        "The Party Leader kept *Allow Public Party Link* OFF in **LightWatch → Invite**."
    );
  }

  const inviterName = (nick || user?.global_name || user?.username || "Squad Leader").slice(0, 32);
  const invitePayload = buildThreeButtonInviteMessage(
    inviterName,
    decoded.cleanCode,
    decoded.displayCode,
    decoded.lockMode,
    decoded.isShortCode ? null : decoded.blocked,
    workerOrigin
  );

  if (friendIds.length > 0 && env.DISCORD_BOT_TOKEN) {
    const results = await Promise.allSettled(
      friendIds.map((fid) => sendDiscordDm(fid, invitePayload, env.DISCORD_BOT_TOKEN))
    );
    const sent = results.filter((r) => r.status === "fulfilled" && r.value).length;
    const failed = friendIds.length - sent;

    return ephemeralReply(
      `Sent LightWatch party invite (\`${decoded.displayCode}\`) via DM to **${sent}/${friendIds.length}** teammate(s).` +
        (failed > 0 ? "\n*Some friends have server DMs disabled — share the code directly or use `voice_channel: true`.*" : "")
    );
  }

  if (shareToVc && guildId && user && env.DISCORD_BOT_TOKEN) {
    const vcId = await getUserVoiceChannelId(guildId, user.id, env.DISCORD_BOT_TOKEN);
    if (!vcId) {
      return ephemeralReply("You don't appear to be in a Voice Channel right now. Join a VC first, or select `friend1..friend5` to DM teammates directly.");
    }

    const posted = await sendChannelMessage(vcId, invitePayload, env.DISCORD_BOT_TOKEN);
    if (posted) {
      return ephemeralReply(`Posted your LightWatch party invite (\`${decoded.displayCode}\`) into your active Voice Channel chat!`);
    }

    return ephemeralReply("Couldn't post in your Voice Channel chat (make sure LightWatch-Beta has **View Channels** & **Send Messages** permission there).");
  }

  return Response.json({
    type: 4,
    data: {
      embeds: invitePayload.embeds,
      components: invitePayload.components,
      flags: wantsPublic ? 0 : EPHEMERAL_FLAG,
    },
  });
}

export async function handleDesktopShareParty(
  request: Request,
  env: DiscordEnv
): Promise<Response> {
  if (!env.BIND_HMAC_SECRET || !env.DISCORD_BOT_TOKEN) {
    return Response.json({ ok: false, message: "LWDB Discord sharing is not configured on the server." }, { status: 500 });
  }

  const body = (await request.json().catch(() => ({}))) as {
    actionToken?: string;
    code?: string;
    displayCode?: string;
    lockMode?: number;
    blockedCodes?: string[];
  };

  const identity = await verifyActionToken(body.actionToken ?? "", env.BIND_HMAC_SECRET);
  if (!identity) {
    return Response.json(
      { ok: false, message: "Your Discord link expired or is invalid. Re-link via /lw bind in Discord." },
      { status: 401 }
    );
  }

  const cleanCode = (body.code ?? "").trim();
  const displayCode = (body.displayCode ?? cleanCode).trim();
  if (!cleanCode) {
    return Response.json({ ok: false, message: "Create a party first before sharing to Discord." }, { status: 400 });
  }

  const workerOrigin = new URL(request.url).origin;
  const invitePayload = buildThreeButtonInviteMessage(
    identity.callsign,
    cleanCode,
    displayCode,
    typeof body.lockMode === "number" ? body.lockMode : 0,
    Array.isArray(body.blockedCodes) ? body.blockedCodes : null,
    workerOrigin
  );

  if (identity.guildId) {
    const vcId = await getUserVoiceChannelId(identity.guildId, identity.userId, env.DISCORD_BOT_TOKEN);
    if (vcId) {
      const postedToVc = await sendChannelMessage(vcId, invitePayload, env.DISCORD_BOT_TOKEN);
      if (postedToVc) {
        return Response.json({
          ok: true,
          delivery: "voice_channel",
          message: `Shared party ${displayCode} directly to your active Discord Voice Channel!`,
        });
      }
    }
  }

  const dmPayload = {
    embeds: [
      {
        ...invitePayload.embeds[0],
        footer: {
          text: `Not in a VC — sent to your DMs so you can forward it or copy code ${displayCode}`,
        },
      },
    ],
    components: invitePayload.components,
  };

  const dmSent = await sendDiscordDm(identity.userId, dmPayload, env.DISCORD_BOT_TOKEN);
  if (dmSent) {
    return Response.json({
      ok: true,
      delivery: "inviter_dm",
      message: `Not in a Discord voice call — sent party ${displayCode} & invite buttons to your Discord DMs!`,
    });
  }

  return Response.json(
    { ok: false, message: "Could not post to VC or DM you (check your Discord DM privacy settings & bot channel permissions)." },
    { status: 502 }
  );
}

function buildThreeButtonInviteMessage(
  inviterName: string,
  cleanCode: string,
  displayCode: string,
  lockMode: number,
  blockedCodes: string[] | null,
  workerOrigin: string
): { embeds: Array<Record<string, unknown>>; components: unknown[] } {
  const lockLabel =
    lockMode === 1
      ? "🔒 Passcode Locked"
      : lockMode === 2
        ? "🦊 Animal Picture Lock"
        : "🔓 Open Room";

  const routingLine =
    blockedCodes !== null ? `\n**Routing:** ${formatServerSummary(blockedCodes)}` : "";

  const openUrl = `${workerOrigin}/open#squad=${encodeURIComponent(cleanCode)}`;
  const shortInviter = inviterName.length > 22 ? inviterName.slice(0, 22) : inviterName;
  const joinLabel = `🟢 Have LightWatch? Join ${shortInviter}`.slice(0, 80);

  const buttons: unknown[] = [];
  if (openUrl.length <= DISCORD_MAX_BUTTON_URL_LEN) {
    buttons.push({
      type: 2,
      style: 5,
      label: joinLabel,
      url: openUrl,
    });
  }
  buttons.push({
    type: 2,
    style: 5,
    label: "⬇️ Don't have LightWatch? Get Now",
    url: GITHUB_RELEASES_URL,
  });
  buttons.push({
    type: 2,
    style: 5,
    label: "📘 What's Project LightWatch?",
    url: GITHUB_REPO_URL,
  });

  return {
    embeds: [
      {
        title: `${inviterName} invited you to join their LightWatch party!`,
        color: COLOR_GREEN,
        description: `**Party Code:** \`${displayCode}\` • **Access:** ${lockLabel}${routingLine}`,
        footer: {
          text: "Project LightWatch • Privacy-first Overwatch 2 datacenter & squad sync (GPL-3.0)",
        },
      },
    ],
    components: [{ type: 1, components: buttons }],
  };
}

async function getUserVoiceChannelId(
  guildId: string,
  userId: string,
  botToken: string
): Promise<string | null> {
  try {
    const res = await fetch(
      `https://discord.com/api/v10/guilds/${guildId}/voice-states/${userId}`,
      {
        headers: {
          Authorization: `Bot ${botToken}`,
          "User-Agent": "DiscordBot (https://github.com/Captain-Cross/Project-LightWatch, 2.4.2)",
        },
      }
    );
    if (!res.ok) return null;
    const data = (await res.json()) as { channel_id?: string | null };
    return data.channel_id || null;
  } catch {
    return null;
  }
}

async function sendDiscordDm(
  userId: string,
  payload: { content?: string; embeds?: unknown[]; components?: unknown[] },
  botToken: string
): Promise<boolean> {
  try {
    const chRes = await fetch("https://discord.com/api/v10/users/@me/channels", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bot ${botToken}`,
        "User-Agent": "DiscordBot (https://github.com/Captain-Cross/Project-LightWatch, 2.4.2)",
      },
      body: JSON.stringify({ recipient_id: userId }),
    });
    if (!chRes.ok) return false;
    const ch = (await chRes.json()) as { id?: string };
    if (!ch.id) return false;

    return await sendChannelMessage(ch.id, payload, botToken);
  } catch {
    return false;
  }
}

async function sendChannelMessage(
  channelId: string,
  payload: { content?: string; embeds?: unknown[]; components?: unknown[] },
  botToken: string
): Promise<boolean> {
  try {
    const res = await fetch(`https://discord.com/api/v10/channels/${channelId}/messages`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bot ${botToken}`,
        "User-Agent": "DiscordBot (https://github.com/Captain-Cross/Project-LightWatch, 2.4.2)",
      },
      body: JSON.stringify(payload),
    });
    return res.ok;
  } catch {
    return false;
  }
}

async function handleRulesCommand(
  options: Array<{ name: string; value?: string | boolean | number }>,
  user: DiscordUser | undefined
): Promise<Response> {
  const rawCode = String(options.find((o) => o.name === "code")?.value ?? "").trim();
  const wantsPublic = Boolean(options.find((o) => o.name === "public")?.value ?? false);

  const decoded = await inspectLwInviteCode(rawCode);
  if (!decoded.valid || decoded.isShortCode) {
    return ephemeralReply("Paste an `LW1-...` backup code to inspect offline rules, or check active rules inside LightWatch.");
  }

  const embed = buildRulesEmbed(decoded, user);
  const allowPub = wantsPublic && decoded.allowPublic;

  return Response.json({
    type: 4,
    data: {
      embeds: [embed],
      flags: allowPub ? 0 : EPHEMERAL_FLAG,
    },
  });
}

function buildRulesEmbed(decoded: DecodedLwInvite, user: DiscordUser | undefined): Record<string, unknown> {
  const author = user?.global_name || user?.username || "Agent";
  const allCodes = Object.keys(DATACENTER_NAMES);
  const blockedSet = new Set(decoded.blocked.map((c) => c.toLowerCase()));
  const openCities = allCodes
    .filter((c) => !blockedSet.has(c))
    .map((c) => `${DATACENTER_NAMES[c]} (\`${c.toUpperCase()}\`)`);
  const blockedCities = decoded.blocked
    .map((c) => `${DATACENTER_NAMES[c.toLowerCase()] ?? c.toUpperCase()} (\`${c.toUpperCase()}\`)`);

  return {
    title: `LightWatch Server Rules • Shared by ${author}`,
    color: COLOR_GOLD,
    description:
      `**Room:** \`${decoded.roomId}\` • **DB:** \`${decoded.dbVersion || "seed"}\`\n` +
      `**Open (${openCities.length}):** ${openCities.length > 0 ? openCities.join(", ") : "None"}\n` +
      `**Blocked (${blockedCities.length}):** ${blockedCities.length > 0 ? blockedCities.join(", ") : "None (Passive Mode)"}`,
  };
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

  const lines = [`**Primary Server:** ${serverLabel} • **Mode:** ${mode.slice(0, 24)}`];
  if (games > 0) lines.push(`**Matches Played:** ${Math.min(Math.round(games), 200)}`);
  if (notes) lines.push(`**Notes:** ${notes}`);

  return Response.json({
    type: 4,
    data: {
      embeds: [
        {
          title: `LightWatch Session Recap • ${player}`,
          color: COLOR_BLURPLE,
          description: lines.join("\n"),
          footer: { text: "Tip: Click Copy for Discord in LightWatch → Matches for full logs" },
        },
      ],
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
  const expectedSig = await signHmacHex(b64, env.BIND_HMAC_SECRET);

  if (!constantTimeEqual(providedSig, expectedSig)) {
    return Response.json(
      { bound: false, message: "Invalid or tampered bind code. Run /lw bind for a fresh code." },
      { status: 401 }
    );
  }

  try {
    const decoded = JSON.parse(new TextDecoder().decode(fromBase64Url(b64))) as {
      u: string;
      un?: string;
      a?: string;
      uid?: string;
      gid?: string;
      ah?: string;
      exp: number;
    };

    if (Math.floor(Date.now() / 1000) > decoded.exp) {
      return Response.json(
        { bound: false, message: "Bind code expired. Click Refresh Code or run /lw bind in Discord." },
        { status: 410 }
      );
    }

    const avatarUrl =
      decoded.a ||
      (decoded.uid && decoded.ah
        ? `https://cdn.discordapp.com/avatars/${decoded.uid}/${decoded.ah}.png?size=128`
        : null);

    const actionPayload = {
      uid: decoded.uid || "",
      un: decoded.un || decoded.u,
      u: decoded.u,
      gid: decoded.gid || "",
      iat: Math.floor(Date.now() / 1000),
    };
    const actB64 = toBase64Url(new TextEncoder().encode(JSON.stringify(actionPayload)));
    const actSig = await signHmacHex(actB64, env.BIND_HMAC_SECRET);
    const actionToken = `LW-ACT-${actB64}-${actSig}`;

    return Response.json({
      bound: true,
      userId: decoded.uid || null,
      username: decoded.un || decoded.u,
      callsign: decoded.u,
      guildId: decoded.gid || null,
      avatarUrl,
      actionToken,
      message: `Linked as ${decoded.u} (zero-OAuth).`,
    });
  } catch {
    return Response.json({ bound: false, message: "Could not decode bind payload." }, { status: 400 });
  }
}

async function verifyActionToken(
  token: string,
  secret: string
): Promise<{ userId: string; username: string; callsign: string; guildId: string } | null> {
  const raw = token.trim();
  if (!raw.startsWith("LW-ACT-")) return null;
  const rest = raw.slice("LW-ACT-".length);
  const lastDash = rest.lastIndexOf("-");
  if (lastDash <= 0) return null;

  const b64 = rest.slice(0, lastDash);
  const providedSig = rest.slice(lastDash + 1);
  const expectedSig = await signHmacHex(b64, secret);
  if (!constantTimeEqual(providedSig, expectedSig)) return null;

  try {
    const p = JSON.parse(new TextDecoder().decode(fromBase64Url(b64))) as {
      uid?: string;
      un?: string;
      u?: string;
      gid?: string;
    };
    if (!p.uid) return null;
    return {
      userId: p.uid,
      username: p.un || p.u || "Agent",
      callsign: p.u || p.un || "Agent",
      guildId: p.gid || "",
    };
  } catch {
    return null;
  }
}

async function inspectLwInviteCode(rawInput: string): Promise<DecodedLwInvite> {
  let cleanCode = rawInput.trim();
  if (cleanCode.startsWith("lightwatch://sync/v1/")) {
    cleanCode = cleanCode.slice("lightwatch://sync/v1/".length).trim();
  } else if (cleanCode.startsWith("lightwatch://join/")) {
    cleanCode = cleanCode.slice("lightwatch://join/".length).trim();
  }

  const stripped = cleanCode.replace(/[\s-]/g, "").toUpperCase();
  if (/^[A-Z0-9]{6,8}$/.test(stripped)) {
    const displayCode = stripped.length === 6 ? `${stripped.slice(0, 3)}-${stripped.slice(3)}` : stripped;
    return {
      valid: true,
      isShortCode: true,
      cleanCode: stripped,
      displayCode,
      roomId: stripped,
      dbVersion: "live",
      blocked: [],
      lockMode: 0,
      allowPublic: true,
    };
  }

  if (!cleanCode.startsWith("LW1-")) {
    return { valid: false, isShortCode: false, cleanCode, displayCode: cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Code must be a 6-character code (e.g. K7M-9P2) or start with LW1-." };
  }

  const body = cleanCode.slice(4);
  const lastDash = body.lastIndexOf("-");
  if (lastDash <= 0) {
    return { valid: false, isShortCode: false, cleanCode, displayCode: cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Missing checksum." };
  }

  const b64 = body.slice(0, lastDash);
  const providedCheck = body.slice(lastDash + 1).toUpperCase();
  const expectedCheck = (await sha256Hex(b64)).slice(0, 4).toUpperCase();

  if (!constantTimeEqual(providedCheck, expectedCheck)) {
    return { valid: false, isShortCode: false, cleanCode, displayCode: cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Checksum mismatch — code is truncated or altered." };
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
      return { valid: false, isShortCode: false, cleanCode, displayCode: cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Missing room ID." };
    }

    return {
      valid: true,
      isShortCode: false,
      cleanCode,
      displayCode: parsed.r,
      roomId: parsed.r,
      dbVersion: parsed.db ?? "",
      blocked: Array.isArray(parsed.b) ? parsed.b : [],
      lockMode: typeof parsed.lm === "number" ? parsed.lm : 0,
      allowPublic: Boolean(parsed.pub),
    };
  } catch {
    return { valid: false, isShortCode: false, cleanCode, displayCode: cleanCode, roomId: "", dbVersion: "", blocked: [], lockMode: 0, allowPublic: false, error: "Corrupted invite payload." };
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

// Pure lowercase hex (0-9a-f) — guaranteed never to contain '-' delimiter characters
async function signHmacHex(data: string, secret: string): Promise<string> {
  const key = await crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(secret),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"]
  );
  const sigBuf = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(data));
  return Array.from(new Uint8Array(sigBuf))
    .slice(0, 10)
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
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
export async function handleDesktopInviteUser(
  request: Request,
  env: DiscordEnv
): Promise<Response> {
  if (!env.BIND_HMAC_SECRET || !env.DISCORD_BOT_TOKEN) {
    return Response.json({ ok: false, message: "LWDB Discord inviting is not configured on the server." }, { status: 500 });
  }

  const body = (await request.json().catch(() => ({}))) as {
    actionToken?: string;
    targetUserId?: string;
    code?: string;
    displayCode?: string;
    lockMode?: number;
    blockedCodes?: string[];
  };

  const identity = await verifyActionToken(body.actionToken ?? "", env.BIND_HMAC_SECRET);
  if (!identity) {
    return Response.json(
      { ok: false, message: "Your Discord link expired or is invalid. Re-link via /lw bind in Discord." },
      { status: 401 }
    );
  }

  const targetId = (body.targetUserId ?? "").trim();
  if (!/^\d{17,22}$/.test(targetId) || targetId === identity.userId) {
    return Response.json({ ok: false, message: "Invalid teammate Discord User ID." }, { status: 400 });
  }

  const cleanCode = (body.code ?? "").trim();
  const displayCode = (body.displayCode ?? cleanCode).trim();
  if (!cleanCode) {
    return Response.json({ ok: false, message: "Create a squad first before inviting past teammates." }, { status: 400 });
  }

  const workerOrigin = new URL(request.url).origin;
  const invitePayload = buildThreeButtonInviteMessage(
    identity.callsign,
    cleanCode,
    displayCode,
    typeof body.lockMode === "number" ? body.lockMode : 0,
    Array.isArray(body.blockedCodes) ? body.blockedCodes : null,
    workerOrigin
  );

  const sent = await sendDiscordDm(targetId, invitePayload, env.DISCORD_BOT_TOKEN);
  if (sent) {
    return Response.json({ ok: true, message: `Sent squad invite (${displayCode}) directly to their Discord DMs!` });
  }

  return Response.json(
    { ok: false, message: "Could not DM that teammate — they may have server DMs disabled or do not share a server with LightWatch-Beta." },
    { status: 403 }
  );
}
