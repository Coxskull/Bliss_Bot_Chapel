// Assembles the reviewed chat-only alpha-public-intake bundle over the deployed
// v61 file set. The repository's newer image Batch modules are excluded because
// they have not been separately authorized for release.
import { createHash } from "node:crypto";
import { mkdir, readFile, writeFile, readdir } from "node:fs/promises";
import { resolve } from "node:path";

const out = process.argv[2];
if (!out) throw Error("Usage: node scripts/ask-alpha-chat-edge-bundle.mjs <empty-output-directory>");
const root = new URL("../", import.meta.url);
const source = name => new URL("supabase/functions/alpha-public-intake/" + name, root);
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
// Deployed v61 file hashes, verified against the owner-deployed chat-only bundle.
const v61 = {
  "academy-reference-guidance.mjs": "eb649c38a7042fa3e1fbc49e70cf1a7fab105b938d2381a454529e80d2969fab",
  "agent-illustration.mjs": "70d7c634c05b03abbcb5691996390925c639d1c3dc6547ee4eeca293394d09fe",
  "ask-alpha-illustration.mjs": "24471f078fb7adac6b1e7bb5abe25477e1eb31d38cba5535cea357b3d58eb86b",
  "ask-alpha.mjs": "17d4b77bc12d04c1ded96174d5d24a55b46fcd7bca6a72a097aba40ef9680373",
  "ghl-payload.mjs": "2fe8a4cb3deb6c025488ff659414bc2f9f702074483240fa81a0cef19d7dad47",
  "ghl-sync.mjs": "eb10faae329e9a2eeb79d55c7fa557a9cbdfd221b4bf420f303c9dda86c74169",
  "index.ts": "f20679761401d6fc853507b2de6eb799e200f3d72b152cf3c9484d0d3ae5d274",
  "marketplace-budget.mjs": "6c92eda84691ef8e869772da4ac7819818b1355aefe237bb6886c6303cfabf9e",
  "marketplace-intake.mjs": "1ba9e9642c79e407381755c68978e8deef2847c99a520f632625a9de4b588e5a",
  "prospect-provenance.mjs": "981f1364888549bf0c3e9ebf627893e3831459f1856a4c3458c9d090562e6205"
};
// Assemble the approved chat artifact independently of unreleased intake changes.
// The v61 hash check below applies to every frozen input, including the budget file.
const reviewed = new Map([
  ["agent-illustration.mjs", "supabase/review/edge-v60/agent-illustration.mjs"],
  ["marketplace-budget.mjs", "supabase/review/edge-v61/marketplace-budget.mjs"]
]);
const changed = new Set(["ask-alpha.mjs"]);
await mkdir(out, { recursive: true });
if ((await readdir(out)).length) throw Error("Output directory must be empty");
const manifest = {};
for (const name of Object.keys(v61)) {
  const bytes = await readFile(reviewed.has(name) ? new URL(reviewed.get(name), root) : source(name));
  const hash = sha(bytes);
  if (changed.has(name) ? hash === v61[name] : hash !== v61[name])
    throw Error(`Unexpected content for ${name}: ${hash}`);
  if (/illustration-batch-results/.test(bytes.toString("utf8"))) throw Error("Unreviewed Batch import in " + name);
  await writeFile(resolve(out, name), bytes);
  manifest[name] = { sha256: hash, changed_from_v61: changed.has(name) };
}
console.log(JSON.stringify({ baseline: "alpha-public-intake v61", files: manifest }, null, 2));
