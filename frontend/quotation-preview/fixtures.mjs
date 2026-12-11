import {SYNTHETIC_NOW, agreementProblem} from './model.mjs';

export function syntheticOffer(currency = 'PHP', scenario = 'AWAITING_ACCEPTANCE') {
  if (scenario === 'EMPTY' || scenario === 'UNAVAILABLE') return null;
  const totals = {PHP: [100000, 5000, 10500, 115500], JPY: [10000, 500, 1050, 11550], KWD: [10000, 500, 1050, 11550]};
  if (!Object.hasOwn(totals, currency)) throw new Error('Unknown fixture currency.');
  const [subtotalMinor, marginMinor, taxMinor, amountMinor] = totals[currency];
  return {
    offerId: '00000000-0000-4000-8000-000000000891', quoteId: '00000000-0000-4000-8000-000000000899',
    offerVersion: 1, currentVersion: scenario === 'SUPERSEDED' ? 2 : 1,
    orderReference: 'SYNTHETIC-UI-V1', currency, subtotalMinor, marginMinor, taxMinor, amountMinor,
    issuedAt: '2026-12-11T06:00:00Z', expiresAt: scenario === 'EXPIRED' ? SYNTHETIC_NOW : '2026-12-13T06:00:00Z',
    offerDigest: 'a'.repeat(64), state: ['MISSING_TERMS', 'UNVERIFIED_TERMS'].includes(scenario) ? 'AWAITING_ACCEPTANCE' : scenario,
    acceptedAt: scenario === 'ACCEPTED' ? SYNTHETIC_NOW : null,
    syntheticTermsVerified: scenario !== 'UNVERIFIED_TERMS',
    termsSha256: 'c'.repeat(64),
    terms: scenario === 'MISSING_TERMS' ? null : {
      schema: 'alpha.custom-quote-terms/v1', scope: 'Synthetic placement record for interface tests only.',
      orderReference: 'SYNTHETIC-UI-V1', offerVersion: 1, currency,
      lines: [{kind: 'CREATOR_PLACEMENT', description: 'Synthetic agreement only. No actual service, delivery or payment is promised.'}],
      servicesMinor: subtotalMinor + marginMinor, taxJurisdiction: 'SYNTHETIC TEST ONLY', taxBasisPoints: 1000,
      taxMinor, totalMinor: amountMinor, validDays: 2, agreementOnly: true, paymentInstructionsIncluded: false
    }
  };
}

export function syntheticPreview(offer, input) {
  if (input.marginBasisPoints !== 500 || input.taxBasisPoints !== 1000 || input.validDays !== 2)
    return {missing: ['No synthetic response exists for changed inputs. No amount was inferred.'], offer: null};
  return {missing: [], offer};
}

export function syntheticAcceptance(offer) {
  let recorded;
  return async (body, loseResponse, now = SYNTHETIC_NOW) => {
    if (body.offerId !== offer.offerId || body.offerDigest !== offer.offerDigest
        || body.termsSha256 !== offer.termsSha256 || !body.acceptedExactTerms)
      return {outcome: 'TERMS_CHANGED_OR_TAMPERED'};
    if (recorded) return recorded.key === body.idempotencyKey
      ? {outcome: 'REPLAYED', acceptedAt: recorded.at} : {outcome: 'ALREADY_ACCEPTED'};
    const problem = agreementProblem(offer, true, now);
    if (problem) return {outcome: 'REFUSED', reason: problem};
    recorded = {key: body.idempotencyKey, at: now};
    return loseResponse ? {outcome: 'UNKNOWN'} : {outcome: 'ACCEPTED', acceptedAt: recorded.at};
  };
}
