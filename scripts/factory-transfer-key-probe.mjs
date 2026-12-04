#!/usr/bin/env node
// Owner-run, read-only check that Bliss's two Factory transfer keys are accepted by the Factory.
// Run with Bliss production's variables injected, never pasted:
//   railway run --service bliss-bot --environment production node scripts/factory-transfer-key-probe.mjs
// It prints only HTTP statuses and Factory error codes, never a key, signature or digest of a key.
//
// Two signed requests, neither of which can store, render or release anything:
//  - status lookup for an all-zero manifest digest (intake key): 404 NOT_FOUND = key accepted, 401 = rejected.
//  - source admission with a deliberately truncated 6-byte body (artwork key): the Factory authenticates
//    before parsing, so 400 INVALID_SOURCE = key accepted (body refused, nothing written), 401 = rejected.
import {createHmac} from "node:crypto";

const ROOT = "https://alpha-hf-factory-engine-staging.up.railway.app/internal/bliss/starter-video/";
const HEX = /^[0-9a-f]{64}$/;
const root = process.env.FACTORY_PROBE_ROOT || ROOT; // test override only
const intake = process.env.BLISS_FACTORY_CREATIVE_INTAKE_HMAC_KEY;
const artwork = process.env.BLISS_FACTORY_PRIVATE_ARTWORK_HMAC_KEY;

const shape = {
  intakeKeyFormat: HEX.test(intake || "") ? "OK" : "MISSING_OR_NOT_64_LOWER_HEX",
  artworkKeyFormat: HEX.test(artwork || "") ? "OK" : "MISSING_OR_NOT_64_LOWER_HEX",
  keysDistinct: !!intake && !!artwork && intake !== artwork
};
const sign = (key, domain, timestamp, body) =>
  createHmac("sha256", Buffer.from(key, "hex")).update(domain + "\n" + timestamp + "\n").update(body).digest("hex");

async function probe(kind, domain, key, body, contentType) {
  const timestamp = String(Math.floor(Date.now() / 1000));
  try {
    const res = await fetch(root + kind, {method: "POST", redirect: "manual", signal: AbortSignal.timeout(20000),
      headers: {"content-type": contentType, "x-alpha-timestamp": timestamp, "x-alpha-signature": sign(key, domain, timestamp, body)},
      body});
    let error = null;
    try { error = (await res.json())?.error ?? null; } catch {}
    return {status: res.status, error: typeof error === "string" ? error.slice(0, 40) : null};
  } catch (e) { return {status: 0, error: e?.name === "TimeoutError" ? "TIMEOUT" : "NETWORK"}; }
}

const result = {schema: "alpha.bliss.factory-transfer-key-probe/v1", checkedAt: new Date().toISOString(), ...shape};
if (shape.intakeKeyFormat === "OK" && shape.artworkKeyFormat === "OK" && shape.keysDistinct) {
  const lookup = Buffer.from(JSON.stringify({schema: "alpha-starter-video-status/v1", manifestSha256: "0".repeat(64)}));
  const s = await probe("status", "alpha-bliss-starter-video-status-v1", intake, lookup, "application/json");
  const truncated = Buffer.from([0, 0, 0, 2, 0x7b, 0x7d]);
  const a = await probe("source", "alpha-bliss-starter-video-source-v1", artwork, truncated, "application/octet-stream");
  result.intakeKey = s.status === 404 && s.error === "NOT_FOUND" ? "ACCEPTED" : s.status === 401 ? "REJECTED" : "INCONCLUSIVE";
  result.artworkKey = a.status === 400 && a.error === "INVALID_SOURCE" ? "ACCEPTED" : a.status === 401 ? "REJECTED" : "INCONCLUSIVE";
  result.observed = {status: s, source: a};
}
result.verdict = result.intakeKey === "ACCEPTED" && result.artworkKey === "ACCEPTED" ? "PASS" : "STOP";
console.log(JSON.stringify(result, null, 2));
process.exitCode = result.verdict === "PASS" ? 0 : 1;
