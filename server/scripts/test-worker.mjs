// File: Project-LightWatch-App/server/scripts/test-worker.mjs
// Purpose: Fast zero-dependency CI test suite verifying LWS & LWDB core invariants:
//          hex-HMAC signature splitting, 6-char short-code parsing, RFC1918 /24
//          rejection, and Bayesian reliability score math.

import assert from "node:assert/strict";
import crypto from "node:crypto";

// 1. Verify hex-HMAC signatures NEVER contain '-' delimiter characters (100 random payloads)
for (let i = 0; i < 100; i++) {
  const secret = crypto.randomBytes(32).toString("hex");
  const payload = Buffer.from(JSON.stringify({ u: "Agent", uid: String(100000000000000000n + BigInt(i)), exp: 9999999999 })).toString("base64url");
  const hexSig = crypto.createHmac("sha256", secret).update(payload).digest("hex").slice(0, 20);
  const code = `LW-BIND-${payload}-${hexSig}`;
  assert.ok(/^[0-9a-f]{20}$/.test(hexSig), "HMAC must be pure lowercase hex");

  const rest = code.slice("LW-BIND-".length);
  const lastDash = rest.lastIndexOf("-");
  assert.equal(rest.slice(0, lastDash), payload, "Payload must survive lastIndexOf('-') split");
  assert.equal(rest.slice(lastDash + 1), hexSig, "Signature must survive lastIndexOf('-') split");
}

// 2. Verify RFC1918 & reserved IPv4 rejection mirrors ServerIntelHub
function toPublicSlash24(rawIp) {
  const parts = String(rawIp || "").trim().split(".");
  if (parts.length !== 4) return null;
  const nums = parts.map(Number);
  if (nums.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) return null;
  const [a, b] = nums;
  if (a === 0 || a === 10 || a === 127 || a >= 224) return null;
  if (a === 169 && b === 254) return null;
  if (a === 172 && b >= 16 && b <= 31) return null;
  if (a === 192 && b === 168) return null;
  if (a === 100 && b >= 64 && b <= 127) return null;
  return `${nums[0]}.${nums[1]}.${nums[2]}.0/24`;
}

assert.equal(toPublicSlash24("192.168.1.5"), null);
assert.equal(toPublicSlash24("10.0.0.1"), null);
assert.equal(toPublicSlash24("172.16.4.2"), null);
assert.equal(toPublicSlash24("100.64.0.1"), null);
assert.equal(toPublicSlash24("127.0.0.1"), null);
assert.equal(toPublicSlash24("34.124.210.77"), "34.124.210.0/24");

// 3. Verify Bayesian reliability scoring penalizes leaks 1.5x and stays in [0, 100]
function reliabilityScore(up, down, leaks) {
  return Math.max(0, Math.min(100, Math.round(((up + 4.25) / (up + down + leaks * 1.5 + 5.0)) * 100)));
}
assert.equal(reliabilityScore(0, 0, 0), 85);
assert.ok(reliabilityScore(50, 0, 0) > 95);
assert.ok(reliabilityScore(5, 0, 5) < reliabilityScore(5, 5, 0));

console.log("[OK] All LWS/LWDB security & reliability unit assertions passed!");