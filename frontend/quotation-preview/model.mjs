export const SYNTHETIC_NOW = '2026-12-11T06:00:00Z';
const exponents = {PHP: 2, JPY: 0, KWD: 3};
const states = new Set(['AWAITING_ACCEPTANCE', 'SUPERSEDED', 'EXPIRED', 'ACCEPTED']);

export function previewEnabled(url) {
  return ['http:', 'https:'].includes(url.protocol)
    && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)
    && url.searchParams.get('synthetic') === '1';
}

export function formatMinor(amount, currency) {
  if (!Number.isSafeInteger(amount) || amount < 0 || !Object.hasOwn(exponents, currency)) return null;
  const exponent = exponents[currency];
  const digits = String(amount).padStart(exponent + 1, '0');
  return (exponent ? digits.slice(0, -exponent) + '.' + digits.slice(-exponent) : digits) + ' ' + currency;
}

export function termsProblem(offer) {
  if (!offer) return 'No offer is available.';
  const terms = offer.terms;
  if (terms?.schema !== 'alpha.custom-quote-terms/v1' || typeof terms.scope !== 'string' || !terms.scope.trim()
      || !Array.isArray(terms.lines) || terms.lines.length === 0
      || !terms.lines.every(t => t?.kind === 'CREATOR_PLACEMENT' && typeof t.description === 'string' && t.description.trim())
      || !/^[a-f0-9]{64}$/.test(offer.termsSha256 ?? '')) return 'Immutable terms are missing. Agreement is disabled.';
  if (terms.orderReference !== offer.orderReference || terms.offerVersion !== offer.offerVersion
      || terms.currency !== offer.currency || terms.totalMinor !== offer.amountMinor
      || !Number.isSafeInteger(terms.servicesMinor) || terms.servicesMinor <= 0
      || !Number.isSafeInteger(terms.taxMinor) || terms.taxMinor < 0
      || terms.servicesMinor + terms.taxMinor !== terms.totalMinor
      || typeof terms.taxJurisdiction !== 'string' || !terms.taxJurisdiction.trim()
      || !Number.isInteger(terms.taxBasisPoints) || terms.taxBasisPoints < 0
      || !Number.isInteger(terms.validDays) || terms.validDays < 1 || terms.validDays > 30
      || terms.agreementOnly !== true || terms.paymentInstructionsIncluded !== false)
    return 'Terms do not match the offer or are incomplete. Agreement is disabled.';
  if (offer.syntheticTermsVerified !== true) return 'Terms are unverified. Agreement is disabled.';
  if (!formatMinor(offer.amountMinor, offer.currency) || offer.amountMinor === 0
      || !/^[a-f0-9]{64}$/.test(offer.offerDigest ?? '')
      || !/^[a-f0-9-]{36}$/.test(offer.offerId ?? '')
      || !states.has(offer.state) || !Number.isInteger(offer.offerVersion) || offer.offerVersion < 1
      || !Number.isInteger(offer.currentVersion) || offer.currentVersion < 1
      || !Number.isFinite(Date.parse(offer.expiresAt))) return 'Offer data is incomplete or invalid. Agreement is disabled.';
  return null;
}

export function agreementProblem(offer, consent, now = SYNTHETIC_NOW, pending = false) {
  const problem = termsProblem(offer);
  if (problem) return problem;
  if (!consent) return 'Review the exact terms and explicitly agree first.';
  if (pending) return null;
  if (offer.state === 'ACCEPTED') return 'This synthetic offer is already accepted.';
  if (offer.state === 'SUPERSEDED' || offer.offerVersion !== offer.currentVersion) return 'This offer was superseded. Review the current version.';
  if (!Number.isFinite(Date.parse(now)) || offer.state === 'EXPIRED' || Date.parse(now) >= Date.parse(offer.expiresAt)) return 'This offer has expired.';
  return null;
}

export function acceptanceBody(offer, consent, idempotencyKey) {
  if (termsProblem(offer) || consent !== true || !/^[a-f0-9-]{36}$/.test(idempotencyKey ?? '')) throw new Error('Invalid synthetic acceptance request.');
  return Object.freeze({offerId: offer.offerId, offerDigest: offer.offerDigest, termsSha256: offer.termsSha256, idempotencyKey, acceptedExactTerms: true});
}

export function createAgreementSession(offer, newKey) {
  let body;
  let pending = false;
  let complete = false;
  let busy = false;
  return {
    get pending() { return pending; },
    get complete() { return complete; },
    get body() { return body; },
    async submit(adapter, consent, loseResponse = false, now = SYNTHETIC_NOW) {
      if (busy || complete) throw new Error('No new submission is allowed.');
      const problem = agreementProblem(offer, consent, now, pending);
      if (problem) throw new Error(problem);
      body ??= acceptanceBody(offer, consent, newKey());
      busy = true;
      try {
        const result = await adapter(body, loseResponse, now);
        pending = result.outcome === 'UNKNOWN';
        complete = result.outcome === 'ACCEPTED' || result.outcome === 'REPLAYED';
        return result;
      } catch {
        pending = true;
        return {outcome: 'UNKNOWN'};
      } finally { busy = false; }
    }
  };
}
