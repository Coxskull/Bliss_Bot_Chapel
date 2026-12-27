import "jsr:@supabase/functions-js/edge-runtime.d.ts";
import { createClient } from "npm:@supabase/supabase-js@2.95.0";
import { deliverToGhl } from "./ghl-sync.mjs";
import { handleAskAlpha } from "./ask-alpha.mjs";
import { handleIllustration, illustrationReadiness } from "./ask-alpha-illustration.mjs";
import { executeAgentIllustration } from "./agent-illustration.mjs";
import { BUDGET_NOTICE, normalizeStructuredAdvertiser } from "./marketplace-intake.mjs";
import { prospectPresentationRef, recordProspectProvenance } from "./prospect-provenance.mjs";

// Public interest requests are not account enrollment, advertiser purchases,
// creator verification, or a pathway into protected Railway workspaces.
// All writes use a server-side credential, never shipped to browser code.
const allowed = new Set([
  "https://alphacreativecontent.com",
  "https://www.alphacreativecontent.com",
  "https://app.alphacreativecontent.com",
  "https://bliss-bot.vercel.app"
]);
const notice = BUDGET_NOTICE;
const supportedNotices = new Set([
  "AGM-INTEREST-2026-11-05",
  "AGM-INTEREST-2026-11-05-GHL",
  "AGM-INTEREST-2026-11-08-GHL-01",
  notice
]);
const jsonHeaders = { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff" };
const out = (origin: string | null, payload: unknown, status = 200): Response => {
  const headers = new Headers(jsonHeaders);
  if (origin && allowed.has(origin)) {
    headers.set("Access-Control-Allow-Origin", origin);
    headers.set("Vary", "Origin");
  }
  return new Response(JSON.stringify(payload), { status, headers });
};
const trimmed = (value: unknown, max: number) =>
  typeof value === "string" && value.length <= max * 2 ? value.trim() : null;
const validEmail = (email: string): boolean =>
  email.length <= 254 && /^[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}$/i.test(email);
const validUrl = (url: string): boolean => {
  if (url.length > 500) return false;
  try {
    const parsed = new URL(url);
    return parsed.protocol === "https:" && !!parsed.hostname.includes(".")
      && !parsed.username && !parsed.password
      && !/^(localhost|127\.|10\.|192\.168\.|169\.254\.)/i.test(parsed.hostname);
  } catch { return false; }
};
const validUuid = (value: unknown): value is string =>
  typeof value === "string" && /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(value);

Deno.serve(async (req: Request) => {
  const origin = req.headers.get("Origin");
  // Machine lane: independent signed authorization, never a browser-origin bypass.
  if (new URL(req.url).searchParams.get("lane") === "agent-illustration") {
    const dbUrl = Deno.env.get("SUPABASE_URL");
    const secret = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY");
    if (!dbUrl || !secret) return out(null, { error: "AI_SERVICE_NOT_CONFIGURED" }, 503);
    const client = createClient(dbUrl, secret, { auth: { autoRefreshToken: false, persistSession: false } });
    return await executeAgentIllustration({ req, client, out });
  }
  // Explicit read-only public health probe. No provider or database call.
  // All generation and intake POSTs still require the existing origin boundary.
  if (req.method === "GET" && new URL(req.url).searchParams.get("check") === "illustration") {
    const reason = illustrationReadiness(req);
    return out(origin, { status: reason ? "UNAVAILABLE" : "CONFIGURED", reason,
      provider_called: false, reservation_created: false }, 200);
  }
  const connectionProbe = new URL(req.url).searchParams.get("lane") === "illustration-connection";
  if (!origin || !allowed.has(origin)) {
    if (connectionProbe) console.info("ASK_ALPHA_IMAGE_CONNECTION_ORIGIN_REJECTED", origin ? "unapproved" : "missing");
    return out(null, { error: "This form is available from ALPHA's official website only." }, 403);
  }
  if (req.method === "OPTIONS") {
    return new Response(null, { status: 204, headers: {
      "Access-Control-Allow-Origin": origin,
      "Access-Control-Allow-Methods": "POST, OPTIONS",
      "Access-Control-Allow-Headers": "Content-Type",
      "Access-Control-Max-Age": "600",
      "Vary": "Origin"
    } });
  }
  if (req.method !== "POST") return out(origin, { error: "Method not allowed" }, 405);
  if (!(req.headers.get("Content-Type") || "").toLowerCase().startsWith("application/json"))
    return out(origin, { error: "Expected JSON" }, 415);
  if (Number(req.headers.get("Content-Length") || "0") > 6500)
    return out(origin, { error: "Submission too large" }, 413);

  let payload: Record<string, unknown>;
  try {
    const body = await req.text();
    if (body.length > 6000) return out(origin, { error: "Submission too large" }, 413);
    const parsed = JSON.parse(body);
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) throw Error("Invalid body");
    payload = parsed;
  } catch { return out(origin, { error: "Invalid submission" }, 400); }

  // The app homepage may use chat, not corporate intake or image generation.
  if (origin === "https://app.alphacreativecontent.com" && payload.action !== "ask_alpha")
    return out(origin, { error: "This action is available from ALPHA's corporate website only." }, 403);

  // Diagnostic route never calls a provider, even if a client supplies consent.
  if (connectionProbe) {
    if (payload.action !== "ask_alpha_illustration" || payload.image_processing_consent !== false)
      return out(origin, { error: "INVALID_CONNECTION_PROBE" }, 400);
    console.info("ASK_ALPHA_IMAGE_CONNECTION_ORIGIN_ACCEPTED");
    return out(origin, { error: "ILLUSTRATION_CONSENT_REQUIRED" }, 403);
  }

  // Task #20 is a separately consent-gated action within this EXISTING intake
  // function. It cannot request a CRM contact, protected role or campaign action.
  if (payload.action === "ask_alpha" || payload.action === "ask_alpha_illustration") {
    const dbUrl = Deno.env.get("SUPABASE_URL");
    const secret = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY");
    if (!dbUrl || !secret) return out(origin, { error: "AI_SERVICE_NOT_CONFIGURED" }, 503);
    const client = createClient(dbUrl, secret, {
      auth: { autoRefreshToken: false, persistSession: false }
    });
    return payload.action === "ask_alpha_illustration"
      ? await handleIllustration({ payload, req, client, origin, out })
      : await handleAskAlpha({ payload, req, client, origin, out });
  }

  // Honeypot: no submission or personal-data write for automated fills.
  if (payload.middle_name) return out(origin, { error: "Unable to accept this submission" }, 400);
  const kind = payload.kind;
  const full_name = trimmed(payload.full_name, 120);
  const rawEmail = trimmed(payload.email, 254);
  const email = rawEmail?.toLowerCase() ?? null;
  const organization = trimmed(payload.organization ?? "", 160);
  const website = trimmed(payload.website ?? "", 500);
  const rawMarket = trimmed(payload.market ?? "", 120);
  const category = trimmed(payload.category ?? "", 80);
  const description = trimmed(payload.description ?? "", 800);
  const ack = payload.processing_acknowledged === true;
  const adult = payload.adult_confirmed === true;
  const marketing = payload.marketing_opt_in === true;
  const key = payload.request_key;
  const expected = supportedNotices.has(String(payload.notice_version));
  const contactConsent = payload.contact_consent === true;
  let structured = null;
  if (kind === "advertiser" && payload.notice_version === notice) {
    try { structured = normalizeStructuredAdvertiser(payload); }
    catch { return out(origin, { error: "Please check the campaign budget, market, media, language and consent fields." }, 422); }
  }
  // Compare and persist the normalized market label on every retry. The browser
  // form's structured market code is not the legacy free-text market field.
  const market = structured?.market ?? rawMarket;

  if (!["creator", "advertiser", "privacy"].includes(String(kind)) ||
      !full_name || full_name.length < 2 || !email || !validEmail(email) ||
      organization === null || website === null || market === null ||
      category === null || description === null ||
      !validUuid(key) || !expected || !ack || !adult ||
      (payload.notice_version === notice && kind !== "privacy" && !contactConsent) ||
      (kind === "advertiser" && payload.notice_version === notice && !structured) ||
      (kind === "creator" && (!website || !validUrl(website) || !market || !category || organization !== "")) ||
      (kind === "advertiser" && (!organization || (!structured && !market) || (website !== "" && !validUrl(website)))) ||
      (kind === "privacy" && !description) ||
      (website && !validUrl(website))) {
    return out(origin, { error: "Please complete the required fields, review the privacy notice, and try again." }, 422);
  }

  const dbUrl = Deno.env.get("SUPABASE_URL");
  const keySecret = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY");
  if (!dbUrl || !keySecret) return out(origin, { error: "Intake is temporarily unavailable; nothing was submitted." }, 503);

  const client = createClient(dbUrl, keySecret, {
    auth: { autoRefreshToken: false, persistSession: false }
  });
  const row = {
    request_key: key, kind, full_name, email, organization,
    website, market, category, description,
    processing_acknowledged: true,
    adult_confirmed: true,
    marketing_opt_in: marketing,
    contact_consent: contactConsent,
    contact_consent_version: contactConsent ? payload.notice_version : null,
    contact_consent_at: contactConsent ? new Date().toISOString() : null,
    ...(structured ?? {}),
    notice_version: payload.notice_version
  };
  try {
    const { data, error } = await client.from("alpha_public_intake_requests")
      .insert(row).select("id,created_at").single();
    let record = data;
    // True only when this request created the inquiry; a replay of an existing request key is not.
    const created = !error && !!data;
    if (error) {
      if (error.code === "23505") {
        // Same random request key and the identical submitted information only.
        // Never disclose another person's previously stored request.
        const old = await client.from("alpha_public_intake_requests")
          .select("id,created_at,kind,email,full_name,organization,website,market,category,description,marketing_opt_in,contact_consent,contact_consent_version,budget_amount,budget_amount_minor,budget_currency,market_code,campaign_objective,preferred_media_formats,audience_requirements,preferred_languages,notice_version")
          .eq("request_key", key).maybeSingle();
        const existing = old.data;
        if (!existing || old.error ||
            existing.kind !== kind || existing.email !== email ||
            existing.full_name !== full_name || existing.organization !== organization ||
            existing.website !== website || existing.market !== market ||
            existing.category !== category || existing.description !== description ||
            existing.marketing_opt_in !== marketing ||
            existing.contact_consent !== contactConsent ||
            existing.contact_consent_version !== (contactConsent ? payload.notice_version : null) ||
            Number(existing.budget_amount_minor ?? 0) !== (structured?.budget_amount_minor ?? 0) ||
            existing.budget_currency !== (structured?.budget_currency ?? null) ||
            existing.market_code !== (structured?.market_code ?? null) ||
            existing.campaign_objective !== (structured?.campaign_objective ?? null) ||
            JSON.stringify(existing.preferred_media_formats ?? null) !== JSON.stringify(structured?.preferred_media_formats ?? null) ||
            existing.audience_requirements !== (structured?.audience_requirements ?? null) ||
            JSON.stringify(existing.preferred_languages ?? null) !== JSON.stringify(structured?.preferred_languages ?? null) ||
            existing.notice_version !== payload.notice_version)
          return out(origin, { error: "A request already exists for these details." }, 409);
        record = { id: existing.id, created_at: existing.created_at };
      } else if (error.code === "P0001") {
        return out(origin, { error: "The form is temporarily at capacity. Please try again later." }, 429);
      } else {
        return out(origin, { error: "We could not save your request. Please try again." }, 503);
      }
    }
    if (!record) return out(origin, { error: "We could not confirm a saved request." }, 503);
    const receipt = await client.from("alpha_public_intake_receipts")
      .select("id,recorded_at").eq("request_id", record.id).single();
    if (receipt.error || !receipt.data)
      return out(origin, { error: "We could not verify your receipt. Please use the same page to retry." }, 503);
    // T01 conversion provenance: a separate best-effort row, never part of the request or its retry identity.
    await recordProspectProvenance(client, record.id, prospectPresentationRef(kind, payload.prospect_presentation_ref), created);
    // The authoritative Supabase receipt remains the source of truth.
    // HighLevel delivery may be pending, disabled or temporarily unavailable.
    // Only NEW notice-version creator/advertiser submissions are eligible;
    // privacy requests and legacy-consent records are NEVER forwarded.
    if ((kind === "creator" || kind === "advertiser") &&
        payload.notice_version === notice) {
      try { await deliverToGhl(client, record.id); } catch { /* never lose intake */ }
    }
    return out(origin, {
      status: "RECEIVED_NOT_YET_VERIFIED",
      receipt_id: receipt.data.id,
      received_at: receipt.data.recorded_at
    }, 201);
  } catch {
    return out(origin, { error: "We could not confirm the request. Please retry." }, 503);
  }
});
