import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { PRESENTATION_REF, prospectPresentationRef, recordProspectProvenance } from "../supabase/functions/alpha-public-intake/prospect-provenance.mjs";

const ref = "0b8f2c2e-6a1d-4c3e-9f00-1a2b3c4d5e6f.ro";

test("only an advertiser's exact presentation id is accepted", () => {
  assert.equal(prospectPresentationRef("advertiser", ref), ref);
  for (const bad of [null, "", ref.toUpperCase(), ref + "x", ref.slice(0, 36), "x" + ref, ref.replace(".ro", ".rom"),
    "0b8f2c2e-6a1d-0c3e-9f00-1a2b3c4d5e6f.ro", "<script>.ro", 7])
    assert.equal(prospectPresentationRef("advertiser", bad), null);
  assert.equal(prospectPresentationRef("creator", ref), null);
  assert.equal(prospectPresentationRef("privacy", ref), null);
});

test("provenance is best effort and never throws or loses the intake", async () => {
  const calls = [];
  const client = (result) => ({ from: (t) => ({ insert: async (row) => { calls.push([t, row]); if (result instanceof Error) throw result; return result; } }) });
  assert.equal(await recordProspectProvenance(client({ error: null }), "req-1", null), "NONE");
  assert.equal(calls.length, 0);
  assert.equal(await recordProspectProvenance(client({ error: null }), "req-1", ref), "RECORDED");
  assert.deepEqual(calls.at(-1), ["alpha_public_intake_prospect_provenance", { request_id: "req-1", presentation_ref: ref }]);
  assert.equal(await recordProspectProvenance(client({ error: { code: "23505" } }), "req-1", ref), "ALREADY_RECORDED");
  assert.equal(await recordProspectProvenance(client({ error: { code: "42P01" } }), "req-1", ref), "NOT_RECORDED"); // table not yet applied
  assert.equal(await recordProspectProvenance(client(new Error("network")), "req-1", ref), "NOT_RECORDED");
});

test("edge, browser and migration share the same contract and keep the inquiry independent", () => {
  const edge = readFileSync(new URL("../supabase/functions/alpha-public-intake/index.ts", import.meta.url), "utf8");
  const js = readFileSync(new URL("../frontend/public/alpha-intake.js", import.meta.url), "utf8");
  const sql = readFileSync(new URL("../supabase/migrations/20261208090000_alpha_intake_prospect_provenance.sql", import.meta.url), "utf8");
  // Recorded only after the authoritative receipt, and never part of the request row or retry comparison.
  assert.ok(edge.indexOf("recordProspectProvenance(") > edge.indexOf('from("alpha_public_intake_receipts")'));
  assert.ok(!/const row = \{[^}]*prospect/s.test(edge));
  assert.ok(js.includes(PRESENTATION_REF.source.slice(1, -1).replace("\\.", "\\\\.")) || js.includes(PRESENTATION_REF.source.slice(1, -1)));
  assert.ok(js.includes("draft.prospect_presentation_ref = ref"));
  assert.match(js, /if \(kind === "advertiser"\) \{\s*\/\/ T01/);
  assert.ok(sql.includes(PRESENTATION_REF.source.slice(1, -1)));
  assert.match(sql, /REVOKE ALL ON public\.alpha_public_intake_prospect_provenance FROM anon, authenticated/);
  assert.match(sql, /ENABLE ROW LEVEL SECURITY/);
  assert.doesNotMatch(sql, /\b(email|full_name|phone)\b/);
});
