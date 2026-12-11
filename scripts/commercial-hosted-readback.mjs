import {createHash} from "node:crypto";
import {execFileSync} from "node:child_process";

const origin = "https://app.alphacreativecontent.com";
const sha = createHash;
const digest = value => sha("sha256").update(value).digest("hex");
const paths = ["/health/live", "/api/auth/session", "/api/advertisers/my-custom-quotes", "/commercial-desk.html",
  "/advertiser-dashboard.html", "/advertiser-dashboard.js", "/advertiser-campaign-drafts.js"];
const results = [];
for (const path of paths) {
  try {
    const response = await fetch(origin + path + "?agm-readback=" + Date.now(), {method: "GET", credentials: "omit",
      cache: "no-store", redirect: "manual", signal: AbortSignal.timeout(15000)});
    const content = await response.text();
    const r = {path, status: response.status};
    if (path === "/api/auth/session" && response.ok) {
      const s = JSON.parse(content);
      r.authenticated = s.isAuthenticated === true;
      r.anonymousAccessDenied = s.accessAllowed === false && s.canWrite === false && s.canReview === false;
    }
    if (path.startsWith("/advertiser-") && response.ok) {
      const source = execFileSync("git", ["show", "origin/main:frontend/public" + path], {cwd: new URL("..", import.meta.url)});
      r.sha256 = digest(content);
      r.matchesMainSource = r.sha256 === digest(source);
    }
    results.push(r);
  } catch { results.push({path, status: "NOT_VERIFIED"}); }
}
console.log(JSON.stringify({at: new Date().toISOString(), origin, authenticatedJourneyVerified: false,
  customerWrites: false, providerCalls: false, results}, null, 2));
