// File: Project-LightWatch-App/scripts/sync-db-from-intel.mjs
// Purpose: Pulls verified community reliability scores & spillover /24 candidates
//          (reports >= 3) from LWS ServerIntelHub, enforces strict CIDR safety guards,
//          and updates data/servers.json for reviewable GitHub PRs.

import fs from "node:fs";
import path from "node:path";

const RELAY_URL =
  process.env.LWS_RELIABILITY_URL ||
  "https://lightwatch-relay.project-lightwatch.workers.dev/api/db/reliability";
const DB_PATH = path.resolve("data/servers.json");

function isSafePublicSlash24(cidr) {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.0\/24$/.exec(String(cidr || "").trim());
  if (!m) return false;
  const [a, b, c] = [Number(m[1]), Number(m[2]), Number(m[3])];
  if ([a, b, c].some((n) => n < 0 || n > 255)) return false;
  if (a === 0 || a === 10 || a === 127 || a >= 224) return false;
  if (a === 169 && b === 254) return false;
  if (a === 172 && b >= 16 && b <= 31) return false;
  if (a === 192 && b === 168) return false;
  if (a === 100 && b >= 64 && b <= 127) return false;
  return true;
}

const rawDb = fs.readFileSync(DB_PATH, "utf8");
const db = JSON.parse(rawDb);

const res = await fetch(RELAY_URL, {
  headers: { "User-Agent": "Project-LightWatch-DB-Sync/2.5" },
});
if (!res.ok) {
  console.error(`Failed to fetch LWS reliability hub: HTTP ${res.status}`);
  process.exit(1);
}

const intel = await res.json();
const dcMap = new Map(db.datacenters.map((d) => [d.code.toLowerCase(), d]));
let changes = 0;

// 1. Merge verified community reliability scores
if (intel.datacenters && typeof intel.datacenters === "object") {
  for (const [code, stats] of Object.entries(intel.datacenters)) {
    const dc = dcMap.get(code.toLowerCase());
    if (!dc) continue;
    const totalVotes = (stats.upvotes || 0) + (stats.downvotes || 0);
    if (totalVotes < 3) continue; // Wait for at least 3 community votes before updating committed DB

    const nextConf = Math.round((Number(stats.reliabilityScore || 85) / 100) * 100) / 100;
    if (dc.confidence_score !== nextConf || dc.reliability_score !== stats.reliabilityScore) {
      dc.confidence_score = nextConf;
      dc.reliability_score = stats.reliabilityScore;
      dc.community_upvotes = stats.upvotes || 0;
      dc.community_downvotes = stats.downvotes || 0;
      dc.community_leaks = stats.leaks || 0;
      changes++;
    }
  }
}

// 2. Promote verified spillover /24 candidates (reports >= 3) into matching datacenter cidrs_v4
if (Array.isArray(intel.spilloverCandidates)) {
  for (const cand of intel.spilloverCandidates) {
    if (!cand.verified || (cand.reports || 0) < 3) continue;
    if (!isSafePublicSlash24(cand.subnetCidr)) continue;
    const dc = dcMap.get(String(cand.suggestedDc || "").toLowerCase());
    if (!dc) continue;

    dc.cidrs_v4 = dc.cidrs_v4 || [];
    if (!dc.cidrs_v4.includes(cand.subnetCidr)) {
      dc.cidrs_v4.push(cand.subnetCidr);
      dc.cidrs_v4.sort();
      console.log(`[PROMOTED] ${cand.subnetCidr} -> ${dc.code} (${cand.reports} reports)`);
      changes++;
    }
  }
}

if (changes === 0) {
  console.log("[OK] No new verified reliability or spillover updates ready to promote.");
  process.exit(0);
}

const today = new Date().toISOString().slice(0, 10).replace(/-/g, ".");
db.db_version = `${today}-intel`;
db.generated_utc = new Date().toISOString().replace(/\.\d{3}Z$/, "Z");

fs.writeFileSync(DB_PATH, JSON.stringify(db, null, 2) + "\n", "utf8");
console.log(`[OK] Updated data/servers.json (${changes} change(s), version ${db.db_version}).`);