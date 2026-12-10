import assert from "node:assert/strict";
import { test } from "node:test";
import { readFileSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parseCsv, preserveEvidence, scanMarkup, portalPages } from "./agm-ui360-inventory.mjs";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
function scan(markup) {
  const rows = [];
  scanMarkup(rows, "frontend/public/fixture.html", markup, "/fixture.html", "Factory AI Max");
  return rows;
}
test("nested forms, fields, actions and disclosures are all inventoried", () => {
  const rows = scan('<form id="application"><input id="email"><select id="market"><option>Manila</option></select><textarea id="brief"></textarea><button id="save">Save</button><a href="/contact.html">Contact</a></form><details id="help"><summary>Help</summary><button id="refresh">Refresh</button></details>');
  assert.equal(rows.filter(row => row.interface_type === "Form").length, 1);
  assert.equal(rows.filter(row => row.interface_type === "Field").length, 3);
  assert.equal(rows.filter(row => row.interface_type === "Button/action").length, 2);
  assert.equal(rows.filter(row => row.interface_type === "Link").length, 1);
  assert.equal(rows.filter(row => row.interface_type === "Disclosure control").length, 1);
  assert.equal(rows.filter(row => row.interface_type === "Disclosure panel").length, 1);
});
test("unrelated preceding controls do not change existing control identities", () => {
  const original = scan('<button id="save">Save</button><a href="/contact.html">Contact</a>');
  const expanded = scan('<input id="new"><button id="save">Save</button><a href="/contact.html">Contact</a>');
  assert.deepEqual(expanded.slice(1).map(row => row.interface_id), original.map(row => row.interface_id));
});
test("regeneration preserves explicit owner and acceptance evidence", () => {
  const fresh = [{ interface_id: "page:1", name: "New source title", design_upgrade_status: "Pending", verification_evidence: "None" }];
  const old = [{ interface_id: "page:1", owner: "Claude Max", design_upgrade_status: "Verified", verification_evidence: "browser-evidence.json", source_path: "old/path" }];
  const [row] = preserveEvidence(fresh, old);
  assert.equal(row.name, "New source title");
  assert.equal(row.owner, "Claude Max");
  assert.equal(row.design_upgrade_status, "Verified");
  assert.equal(row.verification_evidence, "browser-evidence.json");
  assert.equal(row.source_path, undefined);
});
test("CSV round trips quoted commas, quotes and embedded newlines", () => {
  assert.deepEqual(parseCsv('"name","note"\n"a,b","said ""hello""\nnext"\n'), [["name", "note"], ["a,b", 'said "hello"\nnext']]);
  assert.throws(() => parseCsv('"unterminated'), /Unterminated/);
});
test("generated register covers every tracked HTML and source route entry", () => {
  const parsed = parseCsv(readFileSync(resolve(root, "docs/bliss/agm-ui-360-coverage.csv"), "utf8"));
  const columns = parsed.shift();
  const rows = parsed.map(values => Object.fromEntries(columns.map((name, index) => [name, values[index]])));
  const pagePaths = new Set(rows.filter(row => ["Page", "Offline source artifact"].includes(row.interface_type)).map(row => row.source_path));
  const tracked = execFileSync("git", ["ls-files", "-z", "--", "*.html"], { cwd: root }).toString().split("\0").filter(Boolean);
  for (const path of tracked) assert.ok(pagePaths.has(path), path);
  const routes = parseCsv(readFileSync(resolve(root, "docs/bliss/launch-controller-routes.csv"), "utf8")).slice(1);
  assert.equal(rows.filter(row => row.interface_type === "API action").length, routes.length);
  assert.equal(rows.filter(row => row.interface_type === "Generated deployment variant").length, portalPages.length * 2);
  assert.equal(new Set(rows.map(row => row.interface_id)).size, rows.length, "duplicate inventory identities");
  assert.ok(rows.every(row => columns.every(column => typeof row[column] === "string" && row[column].length)));
});
