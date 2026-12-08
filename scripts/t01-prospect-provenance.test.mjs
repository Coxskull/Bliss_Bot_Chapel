import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { PRESENTATION_REF, presentationRefFor, prospectPresentationRef, recordProspectProvenance }
  from "../supabase/functions/alpha-public-intake/prospect-provenance.mjs";

const presentationId = "0b8f2c2e-6a1d-4c3e-9f00-1a2b3c4d5e6f.ro";
// Shared test vector with the Factory (Devin #518): p1- + SHA-256("alpha.presentation-ref/v1\n" + id)[0..32).
const REF = "p1-5508e9c9208ba4a6e5af3acba8cae50f";

test("opaque reference is the shared deterministic derivation and never exposes the discovery id", async () => {
  assert.equal(await presentationRefFor(presentationId), REF);
  assert.match(REF, PRESENTATION_REF);
  assert.ok(!REF.includes(presentationId.slice(0, 8)));
  assert.notEqual(await presentationRefFor(presentationId.replace(".ro", ".en")), REF);
  for (const bad of [null, "", presentationId.toUpperCase(), presentationId.slice(0, 36), presentationId + "x"])
    assert.equal(await presentationRefFor(bad), null);
});

test("only an advertiser's exact opaque reference is accepted", () => {
  assert.equal(prospectPresentationRef("advertiser", REF), REF);
  for (const bad of [null, "", REF.toUpperCase(), REF + "0", REF.slice(0, -1), "p2-" + REF.slice(3), presentationId, 7])
    assert.equal(prospectPresentationRef("advertiser", bad), null);
  assert.equal(prospectPresentationRef("creator", REF), null);
  assert.equal(prospectPresentationRef("privacy", REF), null);
});

// Behavioral model of the edge function's provenance step against a fake table that enforces the migration's
// semantics (PK on request_id, no UPDATE): first submission wins, replays never add or change attribution.
function fakeStore() {
  const rows = new Map();
  const client = { from: (table) => ({ insert: async (row) => {
    assert.equal(table, "alpha_public_intake_prospect_provenance");
    if (rows.has(row.request_id)) return { error: { code: "23505" } };
    rows.set(row.request_id, row.presentation_ref); return { error: null };
  } }) };
  return { rows, client };
}
async function submit(store, { requestId, created, kind = "advertiser", ref }) {
  return recordProspectProvenance(store.client, requestId, prospectPresentationRef(kind, ref), created);
}

test("first submission wins; a replay can neither add nor change the attribution", async () => {
  const s = fakeStore();
  assert.equal(await submit(s, { requestId: "r1", created: true, ref: REF }), "RECORDED");
  const other = "p1-ffffffffffffffffffffffffffffffff";
  assert.equal(await submit(s, { requestId: "r1", created: false, ref: other }), "REPLAY_NOT_RECORDED");
  assert.equal(s.rows.get("r1"), REF);
  // First submission had no reference: a later replay that adds one is ignored.
  assert.equal(await submit(s, { requestId: "r2", created: true, ref: null }), "NONE");
  assert.equal(await submit(s, { requestId: "r2", created: false, ref: REF }), "REPLAY_NOT_RECORDED");
  assert.equal(s.rows.has("r2"), false);
  // Even if a create raced, the table's primary key keeps the first value.
  assert.equal(await submit(s, { requestId: "r1", created: true, ref: other }), "ALREADY_RECORDED");
  assert.equal(s.rows.get("r1"), REF);
  // Malformed or non-advertiser references are never stored.
  assert.equal(await submit(s, { requestId: "r3", created: true, ref: presentationId }), "NONE");
  assert.equal(await submit(s, { requestId: "r4", created: true, kind: "creator", ref: REF }), "NONE");
  assert.equal(s.rows.size, 1);
});

test("a failed provenance write never throws or loses the inquiry", async () => {
  const failing = (result) => ({ from: () => ({ insert: async () => { if (result instanceof Error) throw result; return result; } }) });
  assert.equal(await recordProspectProvenance(failing({ error: { code: "42P01" } }), "r", REF, true), "NOT_RECORDED"); // not yet migrated
  assert.equal(await recordProspectProvenance(failing({ error: { code: "42501" } }), "r", REF, true), "NOT_RECORDED");
  assert.equal(await recordProspectProvenance(failing(new Error("network")), "r", REF, true), "NOT_RECORDED");
});

test("wiring: after the receipt, only for created inquiries, never in the request row or retry identity", () => {
  const edge = readFileSync(new URL("../supabase/functions/alpha-public-intake/index.ts", import.meta.url), "utf8");
  const js = readFileSync(new URL("../frontend/public/alpha-intake.js", import.meta.url), "utf8");
  assert.ok(edge.indexOf("recordProspectProvenance(") > edge.indexOf('from("alpha_public_intake_receipts")'));
  assert.match(edge, /const created = !error && !!data;/);
  assert.match(edge, /recordProspectProvenance\(client, record\.id, prospectPresentationRef\(kind, payload\.prospect_presentation_ref\), created\)/);
  assert.ok(!/const row = \{[^}]*prospect/s.test(edge));
  assert.ok(!/\.select\("id,created_at,kind,[^"]*prospect/.test(edge));
  assert.ok(js.includes("/^p1-[0-9a-f]{32}$/.test(ref)"));
  assert.ok(!js.includes("[0-9a-f]{8}-[0-9a-f]{4}"));
});
