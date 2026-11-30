// File: Project-LightWatch-App/server/scripts/register-commands.mjs
// Purpose: Registers LightWatch-Beta's /lw slash command suite with VC share & friend DMs.

const appId = process.env.DISCORD_APP_ID;
const botToken = process.env.DISCORD_BOT_TOKEN;

if (!appId || !botToken) {
  console.error("Set DISCORD_APP_ID and DISCORD_BOT_TOKEN in your terminal before running.");
  process.exit(1);
}

const commands = [
  {
    name: "lw",
    description: "Project LightWatch party sync, server rules & zero-OAuth Discord linking",
    options: [
      {
        type: 1,
        name: "bind",
        description: "Generate a private 1-click Auto-Link code for LightWatch Desktop",
      },
      {
        type: 1,
        name: "squad",
        description: "Share a LightWatch party invite (6-char code or LW1-) to VC or friend DMs",
        options: [
          { type: 3, name: "code", description: "Your 6-char party code (e.g. K7M-9P2) or LW1- code", required: true },
          { type: 5, name: "voice_channel", description: "Post directly into your active Voice Channel chat", required: false },
          { type: 6, name: "friend1", description: "DM invite directly to teammate #1", required: false },
          { type: 6, name: "friend2", description: "DM invite directly to teammate #2", required: false },
          { type: 6, name: "friend3", description: "DM invite directly to teammate #3", required: false },
          { type: 6, name: "friend4", description: "DM invite directly to teammate #4", required: false },
          { type: 6, name: "friend5", description: "DM invite directly to teammate #5", required: false },
          { type: 5, name: "public", description: "Post publicly in this text channel instead of privately", required: false },
        ],
      },
      {
        type: 1,
        name: "rules",
        description: "Inspect open vs. blocked servers encoded inside an LW1-... invite code",
        options: [
          { type: 3, name: "code", description: "Your LW1-... invite code from LightWatch", required: true },
          { type: 5, name: "public", description: "Post publicly in this channel instead of privately", required: false },
        ],
      },
      {
        type: 1,
        name: "recap",
        description: "Format a LightWatch session recap card (private preview by default)",
        options: [
          { type: 3, name: "server", description: "Primary datacenter code or city (e.g., gsg1, Singapore, ams1)", required: true },
          { type: 4, name: "games", description: "Number of matches played", required: false },
          { type: 3, name: "mode", description: "Game mode (Competitive, QuickPlay, Arcade, Custom)", required: false },
          { type: 3, name: "notes", description: "Optional session notes", required: false },
          { type: 5, name: "public", description: "Post publicly in this channel instead of privately", required: false },
        ],
      },
      { type: 1, name: "status", description: "Check LightWatch relay status and privacy guarantees" },
      { type: 1, name: "help", description: "Show LightWatch commands and emergency Panic Reset hotkey" },
    ],
  },
];

const res = await fetch(`https://discord.com/api/v10/applications/${appId}/commands`, {
  method: "PUT",
  headers: { "Content-Type": "application/json", Authorization: `Bot ${botToken}` },
  body: JSON.stringify(commands),
});

const text = await res.text();
if (!res.ok) {
  console.error(`Failed (${res.status}):`, text);
  process.exit(1);
}

console.log("[OK] Registered updated /lw commands (bind, squad + VC/DM invites, rules, recap, status, help)!");