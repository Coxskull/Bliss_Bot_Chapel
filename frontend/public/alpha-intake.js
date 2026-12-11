(() => {
  "use strict";
  const form = document.querySelector("#alpha-intake-form");
  const status = document.querySelector("#form-status");
  const submit = document.querySelector("#submit-button");
  if (!form || !status || !submit) return;

  const noticeVersion = "AGM-FULL-SPECTRUM-BUDGET-2026-11-08-V1";
  let pendingKey = null;
  let pendingDraft = null;
  let saved = false;
  let submitting = false;
  const field = name => form.elements.namedItem(name);
  // A public, same-origin planning link may prefill ONLY this fixed topic.
  // It must never submit a form, grant consent, or infer an account/order.
  const requestedService = form.dataset.kind === "advertiser"
    ? new URLSearchParams(window.location.search).get("service") : null;
  if (form.dataset.kind === "advertiser" &&
      (requestedService === "planning" || requestedService === "starter" || requestedService === "custom" || requestedService === "illustration")) {
    const description = form.elements.namedItem("description");
    if (description && !description.value) {
      description.value = requestedService === "illustration"
        ? "Please review my illustration request. Creative subject, style and format: [paste or describe your brief here]. This is an inquiry only, not a paid image-generation order."
        : requestedService === "starter" || requestedService === "custom"
        ? "Please send me a customized advertising proposal for my country, preferred currency, customer budget and objectives. Scope and country-specific market evidence must be reviewed; no universal price or minimum or automatic currency conversion applies. I understand this inquiry is free and creates no order or payment obligation."
        : "Please send me a Campaign Planning & Coordination planning-only proposal. I understand that this inquiry is free and creates no order or payment obligation.";
    }
  }

  // Public market links carry only an allowlisted market suggestion.
  // No contact data, consent, order or payment may be prefilled.
  if (form.dataset.kind === "advertiser") {
    const market = new URLSearchParams(window.location.search).get("market");
    const defaults = { MEDELLIN: ["COP","Spanish"], BUCHAREST: ["RON","Romanian"], MANILA: ["PHP",null], KUALA_LUMPUR: ["MYR",null], SANTO_DOMINGO: ["DOP",null], MADRID: ["EUR",null], LISBON: ["EUR",null], VILNIUS: ["EUR",null] };
    if (Object.hasOwn(defaults,market)) {
      const [currency,language] = defaults[market];
      const m = field("market_code"), c = field("budget_currency"), l = field("preferred_languages");
      if (m && !m.value && [...m.options].some(o=>o.value===market)) m.value=market;
      if (c && !c.value && m?.value===market && [...c.options].some(o=>o.value===currency)) c.value=currency;
      if (language && l && !l.value && m?.value===market) l.value=language;
    }
  }

  const value = name => String(field(name)?.value ?? "").trim();
  // Match the existing server-side market/currency rules before submission.
  // Never reinterpret an entered amount or perform a currency conversion.
  const inquiryCurrencies=Object.freeze({SANTO_DOMINGO:"DOP",PANAMA_CITY:"PAB",MEDELLIN:"COP",MANILA:"PHP",KUALA_LUMPUR:"MYR",JAKARTA:"IDR",BUCHAREST:"RON",MADRID:"EUR",LISBON:"EUR",VILNIUS:"EUR"});
  const checked = name => Boolean(field(name)?.checked);
  const checkedValues = name => [...form.querySelectorAll('input[name="' + name + '"]:checked')].map(el => el.value);
  const csvValues = name => value(name).split(",").map(v => v.trim()).filter(Boolean);
  const show = (message, type) => {
    status.hidden = false;
    status.textContent = message;
    status.className = "status " + type;
    status.focus();
  };
  form.addEventListener("input", () => {
    if (saved || submitting) return;
    // Edited drafts are new intents, rather than replay of old parameters.
    pendingKey = null;
    pendingDraft = null;
  });

  form.addEventListener("submit", async e => {
    e.preventDefault();
    if (saved || submitting) return;
    if (!form.reportValidity()) return;
    if (!window.crypto?.randomUUID || !window.fetch) {
      show("Your browser cannot securely submit this form. Please use an updated browser.", "error");
      return;
    }
    const kind = form.dataset.kind;
    const draft = {
      kind,
      full_name: value("full_name"),
      email: value("email"),
      organization: value("organization"),
      website: value("website"),
      market: value("market"),
      category: value("category"),
      description: value("description"),
      middle_name: value("middle_name"),
      processing_acknowledged: checked("processing_acknowledged"),
      adult_confirmed: checked("adult_confirmed"),
      marketing_opt_in: checked("marketing_opt_in"),
      contact_consent: checked("contact_consent"),
      notice_version: noticeVersion
    };
    if (!draft.processing_acknowledged || !draft.adult_confirmed ||
        (kind !== "privacy" && !draft.contact_consent)) {
      show("Please confirm your age, review the Privacy Notice, and choose whether ALPHA may follow up about this inquiry.", "error");
      return;
    }
    if (kind === "advertiser") {
      // T01: a held Factory presentation link may carry its opaque reference (p1-<32 hex>); only that exact
      // shape is sent. It is a claim, never shown, and never changes what the inquiry asks for.
      const ref = new URLSearchParams(window.location.search).get("ref");
      if (ref && /^p1-[0-9a-f]{32}$/.test(ref)) draft.prospect_presentation_ref = ref;
      draft.market_code = value("market_code");
      draft.budget_amount = value("budget_amount");
      draft.budget_currency = value("budget_currency");
      const expectedCurrency = Object.hasOwn(inquiryCurrencies,draft.market_code) ? inquiryCurrencies[draft.market_code] : null;
      if (!expectedCurrency || draft.budget_currency !== expectedCurrency) {
        show(expectedCurrency ? "Select "+expectedCurrency+" for your chosen market and enter your budget in that currency. No conversion is performed." : "Select a supported campaign market.", "error");
        return;
      }
      const budgetPattern = expectedCurrency==="IDR" ? /^(?:0|[1-9][0-9]*)$/ : /^(?:0|[1-9][0-9]*)(?:\.[0-9]{1,2})?$/;
      if (!budgetPattern.test(draft.budget_amount) || Number(draft.budget_amount)<=0) {
        show("Enter a positive budget in "+expectedCurrency+(expectedCurrency==="IDR"?" using whole units.":" with no more than two decimal places."), "error");
        return;
      }
      draft.campaign_objective = value("campaign_objective");
      draft.preferred_media_formats = checkedValues("preferred_media_formats");
      draft.audience_requirements = value("audience_requirements");
      draft.preferred_languages = csvValues("preferred_languages");
      if (draft.preferred_media_formats.length === 0) {
        show("Choose at least one media format you would consider.", "error");
        return;
      }
    }
    if (JSON.stringify(draft) !== pendingDraft || !pendingKey) {
      pendingKey = crypto.randomUUID();
      pendingDraft = JSON.stringify(draft);
    }
    const endpoint = form.dataset.endpoint;
    if (!endpoint || !endpoint.startsWith("https://bkutbglzivfdnoerigyb.supabase.co/functions/v1/alpha-public-intake")) {
      show("The verified submission service is unavailable.", "error");
      return;
    }
    // Freeze the intent until the server confirms or rejects it. Otherwise an
    // edit during an uncertain network response can rotate the request key
    // and accidentally create a second, non-idempotent inquiry on retry.
    const controls = [...form.querySelectorAll("input,textarea,select,button")];
    const previousDisabled = controls.map(el => el.disabled);
    submitting = true;
    controls.forEach(el => { el.disabled = true; });
    submit.textContent = "Submitting…";
    status.hidden = true;
    try {
      const response = await fetch(endpoint, {
        method: "POST",
        mode: "cors",
        credentials: "omit",
        cache: "no-store",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ ...draft, request_key: pendingKey }),
        signal: AbortSignal.timeout(15000)
      });
      const result = await response.json();
      if (response.status === 201 &&
          result?.status === "RECEIVED_NOT_YET_VERIFIED" &&
          /^[0-9a-f-]{36}$/i.test(result.receipt_id ?? "")) {
        saved = true;
        form.querySelectorAll("input,textarea,select,button").forEach(el => { el.disabled = true; });
        show("Your interest request has been saved. Receipt: " + result.receipt_id +
          ". Status: NOT YET VERIFIED. Please keep this receipt for your records.", "success");
      } else {
        show(result?.error || "Your form was not confirmed. Please retry.", "error");
      }
    } catch {
      show("We could not verify a saved submission. Please retry from this page; the same request key will be reused.", "error");
    } finally {
      if (!saved) {
        controls.forEach((el, index) => { el.disabled = previousDisabled[index]; });
        submit.textContent = kind === "privacy" ? "Submit privacy request →" : "Submit interest →";
      }
      submitting = false;
    }
  });
})();
