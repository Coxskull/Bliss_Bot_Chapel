(() => {
  "use strict";
  // AGM-015 T02: the signed-in advertiser states its own budget for one of its saved campaigns. The budget is stored
  // exactly (major-unit decimal in the stated ISO 4217 currency) and only helps ALPHA check a quote against it; it never
  // sets or changes a price. No amount, currency or conversion is suggested by this page.
  const el = id => document.getElementById(id);
  const panel = el("budget-panel"), form = el("budget-form"), campaign = el("budget-campaign");
  const amount = el("budget-amount"), currency = el("budget-currency"), market = el("budget-market"), save = el("budget-save");
  const status = el("budget-status"), current = el("budget-current");
  const drafts = "/api/advertisers/my-campaign-drafts", endpoint = drafts + "/budget";
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const exactAmount = /^(0|[1-9][0-9]{0,15})(\.[0-9]{1,4})?$/, isoCurrency = /^[A-Z]{3}$/, isoCountry = /^[A-Z]{2}$/;
  let generation = 0, csrf = null, busy = false, retry = null;

  const get = path => fetch(path, {credentials: "same-origin", cache: "no-store", headers: {"Accept": "application/json"}});

  // Exact display from integer minor units (no floating point).
  function formatMinor(minor, exponent, code) {
    if (!Number.isSafeInteger(minor) || minor <= 0 || !Number.isInteger(exponent) || exponent < 0 || exponent > 4 || !isoCurrency.test(code))
      return null;
    const digits = String(minor).padStart(exponent + 1, "0");
    const whole = (exponent === 0 ? digits : digits.slice(0, -exponent)).replace(/\B(?=(\d{3})+$)/g, ",");
    return (exponent === 0 ? whole : whole + "." + digits.slice(-exponent)) + " " + code;
  }

  function validBudget(b, campaignId) {
    return b && uuid.test(b.id || "") && (b.campaignId === null || b.campaignId === undefined || uuid.test(b.campaignId)) &&
      typeof b.marketCountry === "string" && /^[A-Z]{2}$/.test(b.marketCountry) &&
      formatMinor(b.amountMinor, b.currencyExponent, b.currency) !== null &&
      typeof b.statedAt === "string" && Number.isFinite(Date.parse(b.statedAt)) &&
      b.source === "ADVERTISER_BUDGET_STATEMENT" && (campaignId === undefined || uuid.test(campaignId));
  }

  // A success receipt must bind the exact decimal request to the stored minor units, without rounding.
  function matchesAmount(b, value) {
    const [whole, fraction = ""] = value.split(".");
    const exponent = b.currencyExponent;
    if (/[1-9]/.test(fraction.slice(exponent))) return false;
    const digits = whole + fraction.slice(0, exponent).padEnd(exponent, "0");
    return BigInt(digits) === BigInt(b.amountMinor);
  }

  function showBudget(b) {
    current.textContent = b
      ? "Current budget for this campaign: " + formatMinor(b.amountMinor, b.currencyExponent, b.currency) +
        " (market " + b.marketCountry + ", stated " + new Date(b.statedAt).toLocaleString() + "). It never sets a price."
      : "No budget stated for this campaign yet.";
  }

  function clear() {
    generation++; csrf = null; busy = false; retry = null;
    panel.hidden = true; form.reset(); campaign.replaceChildren();
    status.textContent = ""; current.textContent = ""; save.disabled = true;
  }

  async function readBudget() {
    const id = campaign.value, gen = generation;
    current.textContent = "";
    if (!uuid.test(id)) return;
    current.textContent = "Checking the budget saved for this campaign…";
    try {
      const response = await get(endpoint + "?campaignId=" + encodeURIComponent(id));
      if (gen !== generation || campaign.value !== id) return;
      if (response.status === 503) { current.textContent = "Budget saving is not available yet."; save.disabled = true; return; }
      if (!response.ok) throw Error("readback");
      const body = await response.json();
      if (gen !== generation || campaign.value !== id) return;
      if (body.stated === false && (body.budget === undefined || body.budget === null)) showBudget(null);
      else if (body.stated === true && validBudget(body.budget, id)) showBudget(body.budget);
      else throw Error("readback");
      save.disabled = busy || !csrf;
    } catch {
      if (gen === generation) current.textContent = "Unable to verify the saved budget. Refresh and try again.";
    }
  }

  async function load() {
    const gen = generation;
    csrf = null; save.disabled = true; campaign.replaceChildren(); current.textContent = ""; status.textContent = "";
    try {
      const session = await get("/api/auth/session");
      if (gen !== generation || !session.ok) throw Error("session");
      const data = await session.json();
      if (gen !== generation || !data.isAuthenticated || typeof data.csrfToken !== "string" || !data.csrfToken) throw Error("session");
      const response = await get(drafts);
      if (gen !== generation || !response.ok) throw Error("readback");
      const rows = await response.json();
      if (gen !== generation) return;
      if (!Array.isArray(rows) || rows.length > 50 || !rows.every(r => r && uuid.test(r.campaignId || "") && typeof r.name === "string" && r.name.length > 0))
        throw Error("readback");
      panel.hidden = false;
      if (!rows.length) { status.textContent = "Save a campaign draft first, then state its budget here."; return; }
      for (const row of rows) {
        const option = document.createElement("option");
        option.value = row.campaignId; option.textContent = row.name;
        campaign.appendChild(option);
      }
      csrf = data.csrfToken;
      campaign.value = rows[0].campaignId;
      await readBudget();
    } catch {
      if (gen !== generation) return;
      panel.hidden = false; csrf = null; save.disabled = true;
      status.textContent = "Unable to verify your saved campaigns. Refresh account status or sign in again.";
    }
  }

  const refusals = {
    BUDGET_AMOUNT_NOT_EXACT_DECIMAL: "Enter the amount as digits with an optional decimal point, without commas or symbols.",
    BUDGET_AMOUNT_NOT_EXACT_MINOR_UNITS: "That currency does not have that many decimal places.",
    BUDGET_AMOUNT_OUT_OF_RANGE: "Enter a budget greater than zero.",
    CURRENCY_UNSUPPORTED: "Enter a supported three-letter ISO currency code.",
    MARKET_COUNTRY_REQUIRED: "Enter the two-letter country code where this campaign will run.",
    MARKET_COUNTRY_INVALID: "Enter the two-letter country code where this campaign will run.",
    MARKET_COUNTRY_MISMATCH: "This campaign is already recorded for a different country. Contact ALPHA to change it.",
    CAMPAIGN_DRAFT_NOT_FOUND: "This campaign is no longer available in your account. Refresh and try again.",
    IDEMPOTENCY_KEY_REUSED: "This request could not be confirmed. Submit the budget again."
  };

  campaign.addEventListener("change", () => { retry = null; status.textContent = ""; readBudget(); });

  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (busy || !csrf || panel.hidden) return;
    const id = campaign.value, value = amount.value.trim(), code = currency.value.trim().toUpperCase();
    const country = market.value.trim().toUpperCase();
    if (!uuid.test(id)) return;
    if (!exactAmount.test(value) || /^0(\.0+)?$/.test(value)) { status.textContent = refusals.BUDGET_AMOUNT_NOT_EXACT_DECIMAL; return; }
    if (!isoCurrency.test(code)) { status.textContent = refusals.CURRENCY_UNSUPPORTED; return; }
    if (!isoCountry.test(country)) { status.textContent = refusals.MARKET_COUNTRY_REQUIRED; return; }
    // The same unchanged request reuses its key, so a retry after an interrupted save never records twice.
    if (!retry || retry.campaignId !== id || retry.amount !== value || retry.currency !== code || retry.marketCountry !== country)
      retry = {campaignId: id, amount: value, currency: code, marketCountry: country, idempotencyKey: crypto.randomUUID()};
    const gen = generation, sent = retry;
    busy = true; save.disabled = true; status.textContent = "Saving budget…";
    try {
      const response = await fetch(endpoint, {method: "POST", credentials: "same-origin", cache: "no-store",
        headers: {"Content-Type": "application/json", "X-CSRF-TOKEN": csrf}, body: JSON.stringify(sent)});
      if (gen !== generation) return;
      if (response.status === 503) { status.textContent = "Budget saving is not available yet. Nothing was saved."; return; }
      if (!response.ok) {
        let code = null;
        try { code = (await response.json()).error; } catch { code = null; }
        if (code === "IDEMPOTENCY_KEY_REUSED") retry = null;
        status.textContent = (refusals[code] || "Budget not accepted.") + " Nothing was saved.";
        return;
      }
      const body = await response.json();
      if (gen !== generation) return;
      if (!validBudget(body?.budget) || typeof body.replay !== "boolean"
          || body.budget.campaignId !== sent.campaignId || body.budget.currency !== sent.currency
          || body.budget.marketCountry !== sent.marketCountry || !matchesAmount(body.budget, sent.amount))
        throw Error("receipt");
      retry = null;
      status.textContent = body.replay ? "Budget already saved." : "Budget saved. No quote, order or charge was created.";
      if (campaign.value === sent.campaignId) showBudget(body.budget);
      if (amount.value.trim() === sent.amount && currency.value.trim().toUpperCase() === sent.currency) { amount.value = ""; }
    } catch {
      if (gen === generation) status.textContent = "Unable to confirm the save. Submit the unchanged budget again.";
    } finally {
      if (gen === generation) { busy = false; save.disabled = !csrf; }
    }
  });

  document.addEventListener("alpha-profile-cleared", clear);
  document.addEventListener("alpha-profile-approved", load);
  clear();
  if (!el("profile-panel").hidden) load();
})();
