// AGM-015 T02 internal Academy console journey. Local Development fixture only (auth disabled, disposable database).
// Requires Playwright on NODE_PATH and Chromium.
const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const pixel = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", "base64");
const other = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGOobwAAAYEBANO3v1QAAAAASUVORK5CYII=", "base64");
(async () => {
  const base = process.env.BLISS_SMOKE_BASE || "http://127.0.0.1:5086";
  assert(["127.0.0.1", "localhost"].includes(new URL(base).hostname));
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || "/usr/bin/chromium", headless: true });
  try {
    const context = await browser.newContext(), page = await context.newPage(), errors = [];
    page.on("pageerror", error => errors.push(error.message));
    async function api(path, data) {
      const result = data ? await context.request.post(base + path, { data }) : await context.request.get(base + path);
      assert(result.ok(), `${path}: ${result.status()} ${await result.text()}`); return result.json();
    }
    assert.equal((await api("/api/auth/session")).authenticationEnabled, false);
    const advertiser = (await api("/api/advertisers"))[0];
    const workspace = await api("/api/wedding-planner/workspaces", { advertiserId: advertiser.id, sourceSystem: "T02_CONSOLE_SMOKE", idempotencyKey: crypto.randomUUID() });
    const ws = workspace.workspaceId;
    await page.goto(`${base}/internal-academy-assessment.html?workspace=${ws}`);
    await page.waitForFunction(() => document.querySelector("#status").textContent.startsWith("Operator"));
    assert.equal(await page.locator("#workspace").getAttribute("readonly"), "");

    // Brand DNA through the console (fictional test values).
    const fields = { brandName: "TEST T02 Console Pharmacy", niche: "pharmacy", market: "Taipei, Taiwan", language: "English", colors: "Gold",
      font: "Montserrat", goals: "Neighborhood awareness", restrictions: "No medical claims" };
    for (const [name, value] of Object.entries(fields)) await page.locator(`#brand-form [name="${name}"]`).fill(value);
    await page.getByRole("button", { name: "Save draft", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent === "Brand DNA draft saved.");
    await page.getByRole("button", { name: "Confirm latest draft", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent === "Brand DNA confirmed.");

    // Brief.
    await page.locator("#family").selectOption("pharmacy");
    await page.locator("#headline").fill(`TEST T02 console ${Date.now()}`); await page.locator("#cta").fill("Visit our store");
    await page.getByRole("button", { name: "Create brief", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent === "Production brief saved.");
    const briefId = await page.locator("#current-brief").textContent();
    assert.match(briefId, /^[0-9a-f-]{36}$/);

    // No candidate yet: assessment disabled.
    assert.equal(await page.locator("#record").isDisabled(), true);

    // Genuine producer upload; a different same-size image under the same label/version is a new key, not a replay.
    await page.locator("#png").setInputFiles({ name: "a.png", mimeType: "image/png", buffer: pixel });
    await page.locator("#upload-label").fill("Draft");
    await page.getByRole("button", { name: "Upload", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent.startsWith("Candidate uploaded"));
    await page.waitForFunction(() => document.querySelector("#image").style.display === "block");
    const history = await api(`/api/wedding-planner/workspaces/${ws}/production/briefs/${briefId}`);
    assert.equal(history.candidates.length, 1);
    // T03: the brief's market/language and grounding are read back and shown before any gate is chosen.
    assert.ok(history.geography && history.geography.market && history.geography.language);
    assert.match(history.geography.evidenceStatus, /^(STAFF_EVIDENCE_RECORDED|NO_EVIDENCE_RECORDED|LOCALE_UNSTATED|RESEARCH_NOT_REQUIRED)$/);
    assert.equal(history.geography.evidenceValidation, "STAFF_RECORDED_NOT_INDEPENDENTLY_VALIDATED");
    assert.match(await page.locator("#geography").textContent(), new RegExp(`Geography: market .* · ${history.geography.evidenceStatus}$`));

    // Assessment stays disabled until every choice is explicit.
    assert.equal(await page.locator("#record").isDisabled(), true);
    await page.locator('#review-form [name="decision"]').selectOption("REVISE");
    for (const gate of ["customization", "originality", "geographicAuthenticity"]) await page.locator(`#review-form [name="${gate}"]`).selectOption("PASS");
    assert.equal(await page.locator("#record").isDisabled(), true);
    await page.locator('#review-form [name="qualityParity"]').selectOption("FAIL");
    assert.equal(await page.locator("#record").isDisabled(), false);
    await page.locator('#review-form [name="rationale"]').fill("Fixture pixel, not a finished advertisement.");
    await page.locator('#review-form [name="repair"]').fill("Replace with a genuinely produced artwork.");
    await page.locator("#record").dblclick(); // a double submit records one assessment
    await page.waitForFunction(() => document.querySelector("#status").textContent === "Assessment recorded.");
    const assessed = await api(`/api/wedding-planner/workspaces/${ws}/production/briefs/${briefId}`);
    assert.equal(assessed.reviews.length, 1);
    assert.equal(assessed.quality, "REVISE");
    assert.equal(assessed.correctionPlan.status, "PLAN_ONLY_NO_GENERATION");
    // The form was reset after reload: choices must be made again.
    assert.equal(await page.locator("#record").isDisabled(), true);

    await page.locator("#png").setInputFiles({ name: "b.png", mimeType: "image/png", buffer: other });
    await page.locator("#upload-label").fill("Draft");
    await page.getByRole("button", { name: "Upload", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent.startsWith("Candidate uploaded"));
    const two = await api(`/api/wedding-planner/workspaces/${ws}/production/briefs/${briefId}`);
    assert.equal(two.candidates.length, 2);
    assert.notEqual(two.candidates[0].imageSha256, two.candidates[1].imageSha256);

    // No-cost offline draft from the confirmed Brand DNA and open brief (deterministic composer, no network).
    // The format is captured once at render: changing the selector afterwards does not change what is uploaded.
    await page.locator("#compose-format").selectOption("square");
    await page.getByRole("button", { name: "Compose preview", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#compose-preview").style.display === "block");
    await page.locator("#compose-format").selectOption("landscape");
    // Switching to another brief discards the stale preview and disables its upload.
    await page.locator("#headline").fill(`TEST T02 second brief ${Date.now()}`); await page.locator("#cta").fill("Call today");
    await page.getByRole("button", { name: "Create brief", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent === "Production brief saved.");
    assert.equal(await page.locator("#compose-preview").isVisible(), false);
    assert.equal(await page.locator("#compose-upload").isDisabled(), true);
    assert.notEqual(await page.locator("#current-brief").textContent(), briefId);
    await page.locator("#brief").selectOption(briefId);
    await page.getByRole("button", { name: "Open", exact: true }).click();
    await page.waitForFunction(id => document.querySelector("#current-brief").textContent === id, briefId);
    assert.equal(await page.locator("#compose-upload").isDisabled(), true);
    await page.locator("#compose-format").selectOption("square");
    await page.getByRole("button", { name: "Compose preview", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#compose-preview").style.display === "block");
    await page.locator("#compose-format").selectOption("landscape"); // after rendering: must not relabel the square bytes
    await page.getByRole("button", { name: "Upload composed draft", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").textContent.startsWith("Composed draft uploaded"));
    const three = await api(`/api/wedding-planner/workspaces/${ws}/production/briefs/${briefId}`);
    assert.equal(three.candidates.length, 3);
    assert.match(three.candidates[2].notes, /offline template composer/);
    assert.equal(three.candidates[2].label, "Offline template draft (square)");

    // A failed image load clears stale state and keeps assessment disabled.
    await page.route("**/candidates/*/image", route => route.fulfill({ status: 409, contentType: "application/json", body: JSON.stringify({ custody: "UNAVAILABLE" }) }));
    await page.getByRole("button", { name: "Open", exact: true }).click();
    await page.waitForFunction(() => document.querySelector("#status").dataset.error === "true");
    assert.equal(await page.locator("#image").isVisible(), false);
    for (const gate of ["decision", "customization", "qualityParity", "originality", "geographicAuthenticity"])
      await page.locator(`#review-form [name="${gate}"]`).selectOption(gate === "decision" ? "PASS" : "PASS");
    assert.equal(await page.locator("#record").isDisabled(), true);

    assert.deepEqual(errors, []);
    console.log("T02 internal console journey PASS: explicit choices, image-gated, byte-bound uploads, single submission, offline no-cost draft. No paid AI calls.");
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exit(1); });
