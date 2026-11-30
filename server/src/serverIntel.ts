// File: Project-LightWatch-App/server/src/serverIntel.ts
// Purpose: Zero-PII Cloudflare SQLite Durable Object aggregating crowdsourced Overwatch
//          server reliability scores (Bayesian-smoothed upvotes/downvotes/leaks) and
//          unmapped spillover /24 subnet candidates to grow Project LightWatch's database.

import { DurableObject } from "cloudflare:workers";

const GITHUB_SERVERS_URL =
  "https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json";
const MAX_FEEDBACK_BYTES = 2048;

interface FeedbackBody {
  datacenterCode?: string;
  confirmedCode?: string;
  remoteServerIp?: string;
  feedback?: "UPVOTE" | "DOWNVOTE" | "TAG" | "EXCLUDED_NONE";
  isUnmappedIp?: boolean;
  blockedLeakDetected?: boolean;
}

export interface DatacenterReliabilityRow {
  code: string;
  upvotes: number;
  downvotes: number;
  leaks: number;
  reliabilityScore: number;
  lastReportDate: string;
}

export interface SubnetCandidateRow {
  subnetCidr: string;
  suggestedDc: string;
  reports: number;
  verified: boolean;
  lastSeenDate: string;
}

export class ServerIntelHub extends DurableObject<unknown> {
  private cachedGithubJson: string | null = null;
  private cachedGithubAtMs = 0;
  private recentSubmissions = new Map<string, number>();

  constructor(ctx: DurableObjectState, env: unknown) {
    super(ctx, env);
    this.ensureSchema();
  }

  private ensureSchema(): void {
    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS dc_reliability (
        dc_code TEXT PRIMARY KEY,
        upvotes INTEGER NOT NULL DEFAULT 0,
        downvotes INTEGER NOT NULL DEFAULT 0,
        leaks INTEGER NOT NULL DEFAULT 0,
        last_report_date TEXT NOT NULL
      );
    `);

    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS subnet_candidates (
        subnet_cidr TEXT NOT NULL,
        suggested_dc TEXT NOT NULL,
        reports INTEGER NOT NULL DEFAULT 0,
        last_seen_date TEXT NOT NULL,
        PRIMARY KEY (subnet_cidr, suggested_dc)
      );
    `);
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);

    // 1. GET /api/db/reliability — Transparent community reliability & spillover candidate report
    if (request.method === "GET" && url.pathname === "/api/db/reliability") {
      return Response.json({
        generatedUtc: new Date().toISOString(),
        privacy: "zero-PII aggregate counts only (no user IDs, no client IPs, no match timestamps)",
        datacenters: this.readReliabilityMap(),
        spilloverCandidates: this.readSubnetCandidates(1),
      });
    }

    // 2. POST /api/db/feedback — Submit anonymous server reliability vote or unmapped /24 tag
    if (request.method === "POST" && url.pathname === "/api/db/feedback") {
      return this.handleFeedbackPost(request);
    }

    // 3. GET /api/db/servers.json — GitHub servers.json enriched with live community reliability
    if (request.method === "GET" && url.pathname === "/api/db/servers.json") {
      return this.handleEnrichedServersJson();
    }

    return new Response("Not Found", { status: 404 });
  }

  private async handleFeedbackPost(request: Request): Promise<Response> {
    const raw = await request.text();
    if (raw.length > MAX_FEEDBACK_BYTES) {
      return Response.json({ ok: false, message: "Payload too large." }, { status: 413 });
    }

    let body: FeedbackBody;
    try {
      body = JSON.parse(raw) as FeedbackBody;
    } catch {
      return Response.json({ ok: false, message: "Invalid JSON." }, { status: 400 });
    }

    // Lightweight anti-spam burst throttle (ephemeral in-memory only; never persisted)
    const ipHint = request.headers.get("CF-Connecting-IP") ?? "anon";
    const rateKey = await shortHash(ipHint);
    const now = Date.now();
    const lastMs = this.recentSubmissions.get(rateKey) ?? 0;
    if (now - lastMs < 4000) {
      return Response.json({ ok: false, message: "Too many feedback submissions; slow down." }, { status: 429 });
    }
    this.recentSubmissions.set(rateKey, now);
    if (this.recentSubmissions.size > 2000) {
      this.recentSubmissions.clear();
    }

    const feedback = String(body.feedback ?? "").toUpperCase();
    if (!["UPVOTE", "DOWNVOTE", "TAG", "EXCLUDED_NONE"].includes(feedback)) {
      return Response.json({ ok: false, message: "Unsupported feedback type." }, { status: 400 });
    }

    const today = new Date().toISOString().slice(0, 10); // Day granularity only
    const detectedCode = sanitizeDcCode(body.datacenterCode);
    const confirmedCode = sanitizeDcCode(body.confirmedCode);
    const targetDc = confirmedCode || detectedCode;

    if (targetDc && targetDc !== "unknown" && targetDc !== "relay" && targetDc !== "none_excluded") {
      const upInc = feedback === "UPVOTE" ? 1 : 0;
      const downInc = feedback === "DOWNVOTE" || feedback === "EXCLUDED_NONE" ? 1 : 0;
      const leakInc = body.blockedLeakDetected ? 1 : 0;

      if (upInc > 0 || downInc > 0 || leakInc > 0) {
        this.ctx.storage.sql.exec(
          `INSERT INTO dc_reliability (dc_code, upvotes, downvotes, leaks, last_report_date)
           VALUES (?, ?, ?, ?, ?)
           ON CONFLICT(dc_code) DO UPDATE SET
             upvotes = upvotes + excluded.upvotes,
             downvotes = downvotes + excluded.downvotes,
             leaks = leaks + excluded.leaks,
             last_report_date = excluded.last_report_date;`,
          targetDc,
          upInc,
          downInc,
          leakInc,
          today
        );
      }
    }

    // Track public IPv4 /24 spillover candidates when unmapped or explicitly re-tagged
    const publicSlash24 = toPublicIpv4Slash24(body.remoteServerIp);
    const suggestedDc = confirmedCode || (feedback === "EXCLUDED_NONE" ? "unwanted_spillover" : "");
    if (publicSlash24 && suggestedDc && (body.isUnmappedIp || feedback === "TAG" || feedback === "DOWNVOTE")) {
      this.ctx.storage.sql.exec(
        `INSERT INTO subnet_candidates (subnet_cidr, suggested_dc, reports, last_seen_date)
         VALUES (?, ?, 1, ?)
         ON CONFLICT(subnet_cidr, suggested_dc) DO UPDATE SET
           reports = reports + 1,
           last_seen_date = excluded.last_seen_date;`,
        publicSlash24,
        suggestedDc,
        today
      );
    }

    return Response.json({
      ok: true,
      recordedDc: targetDc || null,
      recordedSubnet: publicSlash24 || null,
    });
  }

  private async handleEnrichedServersJson(): Promise<Response> {
    const now = Date.now();
    if (!this.cachedGithubJson || now - this.cachedGithubAtMs > 15 * 60 * 1000) {
      try {
        const res = await fetch(GITHUB_SERVERS_URL, {
          headers: { "User-Agent": "Project-LightWatch-LWS/2.5" },
        });
        if (res.ok) {
          this.cachedGithubJson = await res.text();
          this.cachedGithubAtMs = now;
        }
      } catch {}
    }

    if (!this.cachedGithubJson) {
      return Response.json(
        { ok: false, message: "Upstream servers.json temporarily unavailable." },
        { status: 503 }
      );
    }

    try {
      const db = JSON.parse(this.cachedGithubJson) as {
        datacenters?: Array<Record<string, unknown>>;
        [key: string]: unknown;
      };

      const relMap = this.readReliabilityMap();
      if (Array.isArray(db.datacenters)) {
        for (const dc of db.datacenters) {
          const code = String(dc.code ?? "").toLowerCase();
          const stats = relMap[code];
          if (stats) {
            dc.community_upvotes = stats.upvotes;
            dc.community_downvotes = stats.downvotes;
            dc.community_leaks = stats.leaks;
            dc.reliability_score = stats.reliabilityScore;
          }
        }
      }

      db.community_candidates = this.readSubnetCandidates(3);
      return Response.json(db, {
        headers: { "Cache-Control": "public, max-age=180" },
      });
    } catch {
      return new Response(this.cachedGithubJson, {
        headers: { "Content-Type": "application/json; charset=utf-8" },
      });
    }
  }

  private readReliabilityMap(): Record<string, DatacenterReliabilityRow> {
    const out: Record<string, DatacenterReliabilityRow> = {};
    const cursor = this.ctx.storage.sql.exec(
      "SELECT dc_code, upvotes, downvotes, leaks, last_report_date FROM dc_reliability ORDER BY dc_code ASC;"
    );

    for (const row of cursor) {
      const code = String(row.dc_code ?? "").toLowerCase();
      if (!code) continue;
      const upvotes = Number(row.upvotes ?? 0);
      const downvotes = Number(row.downvotes ?? 0);
      const leaks = Number(row.leaks ?? 0);
      // Bayesian smoothed reliability (prior = 85% across 5 virtual votes; leaks weighted 1.5x)
      const score = Math.round(((upvotes + 4.25) / (upvotes + downvotes + leaks * 1.5 + 5.0)) * 100);

      out[code] = {
        code,
        upvotes,
        downvotes,
        leaks,
        reliabilityScore: Math.max(0, Math.min(100, score)),
        lastReportDate: String(row.last_report_date ?? ""),
      };
    }

    return out;
  }

  private readSubnetCandidates(minReports: number): SubnetCandidateRow[] {
    const out: SubnetCandidateRow[] = [];
    const cursor = this.ctx.storage.sql.exec(
      "SELECT subnet_cidr, suggested_dc, reports, last_seen_date FROM subnet_candidates WHERE reports >= ? ORDER BY reports DESC LIMIT 50;",
      minReports
    );

    for (const row of cursor) {
      const reports = Number(row.reports ?? 0);
      out.push({
        subnetCidr: String(row.subnet_cidr ?? ""),
        suggestedDc: String(row.suggested_dc ?? ""),
        reports,
        verified: reports >= 3,
        lastSeenDate: String(row.last_seen_date ?? ""),
      });
    }

    return out;
  }
}

function sanitizeDcCode(raw: string | undefined): string {
  if (!raw) return "";
  const clean = raw.trim().toLowerCase();
  return /^[a-z0-9_]{2,18}$/.test(clean) ? clean : "";
}

function toPublicIpv4Slash24(rawIp: string | undefined): string | null {
  if (!rawIp) return null;
  const parts = rawIp.trim().split(".");
  if (parts.length !== 4) return null;
  const nums = parts.map((p) => Number(p));
  if (nums.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) return null;

  const [a, b] = nums;
  // Reject RFC1918, Loopback, Link-Local, CGNAT (100.64/10), Multicast/Reserved
  if (a === 0 || a === 10 || a === 127 || a >= 224) return null;
  if (a === 169 && b === 254) return null;
  if (a === 172 && b >= 16 && b <= 31) return null;
  if (a === 192 && b === 168) return null;
  if (a === 100 && b >= 64 && b <= 127) return null;

  return `${nums[0]}.${nums[1]}.${nums[2]}.0/24`;
}

async function shortHash(input: string): Promise<string> {
  const buf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(input));
  return Array.from(new Uint8Array(buf))
    .slice(0, 6)
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}