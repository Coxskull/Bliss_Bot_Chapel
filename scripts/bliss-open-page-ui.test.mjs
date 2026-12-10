import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
export const pages = [
  "index", "account-setup", "advertiser-account-privacy", "advertiser-account-terms",
  "advertiser-dashboard", "advertiser-login", "advertiser-operator-review",
  "advertiser-registration", "alpha-privacy", "alpha-terms", "contact",
  "creator-account-privacy", "creator-account-terms", "creator-dashboard",
  "creator-login", "creator-operator-review", "creator-registration",
  "internal-academy-assessment", "join-creator", "login", "oauth-consent",
  "services", "staff-creative-preparation"
];
const read = path => readFileSync(resolve(root, path));
for (const page of pages) {
  const html = read(`frontend/public/${page}.html`).toString();
  assert.match(html, /<body class="[^"]*\bbliss-ui\b/, page);
  assert.equal((html.match(/href="\/bliss-ui.css"/g) || []).length, 1, page);
  assert.equal((html.match(/href="\/favicon.ico"/g) || []).length, 1, page);
  assert.match(html, /<header class="[^"]*\bbliss-header\b/, page);
  assert.match(html, /<footer class="bliss-footer">/, page);
  const header = html.match(/<header\b[\s\S]*?<\/header>/)[0];
  for (const route of ["/", "/services.html", "/contact.html"]) {
    assert.ok(header.includes(`href="${route}"`), `${page}: ${route}`);
  }
  assert.match(header, /<nav aria-label="/, page);
}
const css = read("frontend/public/bliss-ui.css").toString();
assert.match(read("frontend/public/creator-operator-review.html").toString(),
  /<label for="designed-review-file">Fictional demonstration MP4<\/label>/);
assert.match(css, /prefers-reduced-motion:\s*reduce/);
assert.match(css, /:focus-visible/);
assert.match(css, /\[hidden\]\s*\{\s*display:\s*none\s*!important/);
assert.ok(!css.includes("@import"), "Shared shell must work independently of feature-gated stylesheets");
assert.ok(!/https?:/.test(css), "No third-party style or image requests");
assert.match(css, /alpha-global-media-logo\.svg/);
const ico = read("frontend/public/favicon.ico");
assert.deepEqual([...ico.subarray(0, 4)], [0, 0, 1, 0]);
const gate = read("Bliss.Api/Runtime/PublicAdvertiserRegistrationGate.cs").toString();
for (const asset of ["/bliss-ui.css", "/assets/alpha-global-media-logo.svg"]) {
  assert.ok(gate.includes(`"${asset}"`), asset);
}
const portal = read("scripts/build-vercel-portal.mjs").toString();
for (const asset of ["bliss-ui.css", "favicon.ico"]) {
  assert.ok(portal.includes(`copyFile(resolve(source, '${asset}')`), asset);
}
console.log(`BLISS_OPEN_PAGE_UI_STATIC_PASS: ${pages.length} shared shells, navigation, favicon, focus, reduced motion and exact assets`);
