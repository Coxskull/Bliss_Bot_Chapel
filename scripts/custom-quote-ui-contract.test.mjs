import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {previewEnabled, formatMinor, termsProblem, agreementProblem, acceptanceBody, createAgreementSession} from '../frontend/quotation-preview/model.mjs';
import {syntheticOffer, syntheticPreview, syntheticAcceptance} from '../frontend/quotation-preview/fixtures.mjs';

const key = '00000000-0000-4000-8000-000000000001';

test('preview is off by default and requires an explicit flag on an exact loopback hostname', () => {
  for (const url of ['http://127.0.0.1/', 'http://localhost/?synthetic=0', 'https://alphaglobalmedia.com/?synthetic=1',
    'http://localhost.example.com/?synthetic=1', 'http://127.0.0.2/?synthetic=1', 'file:///tmp/index.html?synthetic=1'])
    assert.equal(previewEnabled(new URL(url)), false, url);
  for (const host of ['127.0.0.1', 'localhost', '[::1]'])
    assert.equal(previewEnabled(new URL(`http://${host}:18771/?synthetic=1`)), true);
});

test('money displays exact original minor units with 0, 2 and 3 decimals, never FX or unsafe rounding', () => {
  assert.equal(formatMinor(115500, 'PHP'), '1155.00 PHP');
  assert.equal(formatMinor(11550, 'JPY'), '11550 JPY');
  assert.equal(formatMinor(11550, 'KWD'), '11.550 KWD');
  assert.equal(formatMinor(1, 'KWD'), '0.001 KWD');
  for (const [amount, currency] of [[1.5, 'PHP'], [Number.MAX_SAFE_INTEGER + 1, 'PHP'], [-1, 'PHP'], [100, 'USD'], [100, 'constructor'], [100, 'php']])
    assert.equal(formatMinor(amount, currency), null);
});

test('missing, unverified and malformed immutable terms fail closed without replacement terms', () => {
  for (const scenario of ['MISSING_TERMS', 'UNVERIFIED_TERMS']) {
    const offer = syntheticOffer('PHP', scenario);
    assert.ok(termsProblem(offer));
    assert.throws(() => acceptanceBody(offer, true, key));
  }
  for (const terms of [null, {}, {...syntheticOffer().terms, scope: {}},
    {...syntheticOffer().terms, lines: []}, {...syntheticOffer().terms, lines: [null]}])
    assert.ok(termsProblem({...syntheticOffer(), terms}));
  for (const termsSha256 of [undefined, '', 'bad', 'C'.repeat(64)])
    assert.ok(termsProblem({...syntheticOffer(), termsSha256}));
});

test('reviewed terms schema is complete and bound to the displayed offer fields', () => {
  const offer = syntheticOffer();
  assert.equal(offer.terms.schema, 'alpha.custom-quote-terms/v1');
  assert.equal(termsProblem(offer), null);
  for (const patch of [{schema: 'unknown'}, {orderReference: 'other'}, {offerVersion: 2},
    {currency: 'JPY'}, {totalMinor: 115501}, {servicesMinor: null}, {taxMinor: -1},
    {taxJurisdiction: ''}, {taxBasisPoints: null}, {validDays: 0}, {agreementOnly: false},
    {paymentInstructionsIncluded: true}]) {
    const changed = {...offer, terms: {...offer.terms, ...patch}};
    assert.ok(termsProblem(changed), JSON.stringify(patch));
    assert.throws(() => acceptanceBody(changed, true, key));
  }
});

test('partial or invalid offer data cannot enable agreement', () => {
  for (const patch of [{offerDigest: 'bad'}, {offerId: ''}, {expiresAt: 'unknown'}, {offerVersion: 0},
    {currentVersion: 0}, {amountMinor: 0}, {amountMinor: Number.MAX_SAFE_INTEGER + 1}, {currency: 'USD'}, {state: 'UNKNOWN'}])
    assert.ok(termsProblem({...syntheticOffer(), ...patch}), JSON.stringify(patch));
});

test('explicit consent, current version and strict expiry are required', () => {
  assert.ok(agreementProblem(syntheticOffer(), false));
  assert.equal(agreementProblem(syntheticOffer(), true), null);
  for (const scenario of ['SUPERSEDED', 'EXPIRED', 'ACCEPTED']) assert.ok(agreementProblem(syntheticOffer('PHP', scenario), true));
  assert.ok(agreementProblem({...syntheticOffer(), currentVersion: 2}, true));
  assert.ok(agreementProblem(syntheticOffer(), true, '2026-12-13T06:00:00Z'));
  assert.ok(agreementProblem(syntheticOffer(), true, 'unknown'));
});

test('acceptance body matches the current API shape and carries no client money, identity or time', () => {
  const offer = syntheticOffer();
  const body = acceptanceBody(offer, true, key);
  assert.deepEqual(body, {offerId: offer.offerId, offerDigest: offer.offerDigest, termsSha256: offer.termsSha256, idempotencyKey: key, acceptedExactTerms: true});
  assert.deepEqual(Object.keys(body).sort(), ['acceptedExactTerms', 'idempotencyKey', 'offerDigest', 'offerId', 'termsSha256']);
  assert.equal(Object.isFrozen(body), true);
  assert.throws(() => acceptanceBody(offer, false, key));
  assert.throws(() => acceptanceBody(offer, true, 'bad'));
});

test('staff preview uses fixed fixture responses and refuses changed inputs without browser pricing', () => {
  const offer = syntheticOffer();
  assert.equal(syntheticPreview(offer, {marginBasisPoints: 500, taxBasisPoints: 1000, validDays: 2}).offer, offer);
  for (const input of [{marginBasisPoints: 501, taxBasisPoints: 1000, validDays: 2},
    {marginBasisPoints: 500, taxBasisPoints: 0, validDays: 2}, {marginBasisPoints: 500, taxBasisPoints: 1000, validDays: 3}]) {
    const result = syntheticPreview(offer, input);
    assert.equal(result.offer, null);
    assert.equal(result.missing.length, 1);
  }
});

test('lost response preserves the exact body and key, replay returns the original acceptance time even after expiry', async () => {
  const offer = syntheticOffer();
  let keys = 0;
  const session = createAgreementSession(offer, () => { keys++; return key; });
  const store = syntheticAcceptance(offer);
  const requests = [];
  const adapter = (...args) => { requests.push(args[0]); return store(...args); };
  assert.equal((await session.submit(adapter, true, true)).outcome, 'UNKNOWN');
  assert.equal(session.pending, true);
  assert.equal(session.complete, false);
  const original = session.body;
  const replay = await session.submit(adapter, true, false, '2026-12-14T06:00:00Z');
  assert.deepEqual(replay, {outcome: 'REPLAYED', acceptedAt: '2026-12-11T06:00:00Z'});
  assert.equal(session.body, original);
  assert.equal(session.body.termsSha256, offer.termsSha256);
  assert.equal(requests[0], requests[1]);
  assert.equal(keys, 1);
  assert.equal(session.pending, false);
  assert.equal(session.complete, true);
  await assert.rejects(session.submit(adapter, true));
});

test('unknown transport failures also preserve the request key and do not resubmit automatically', async () => {
  let calls = 0;
  const session = createAgreementSession(syntheticOffer(), () => key);
  const adapter = async () => { calls++; throw new Error('synthetic transport failure'); };
  assert.equal((await session.submit(adapter, true)).outcome, 'UNKNOWN');
  assert.equal(calls, 1);
  assert.equal(session.pending, true);
  assert.equal(session.body.idempotencyKey, key);
  await assert.rejects(session.submit(adapter, false));
  assert.equal(calls, 1);
});

test('overlapping submissions cannot create another request or rotate a key', async () => {
  let resolve;
  let keys = 0;
  const session = createAgreementSession(syntheticOffer(), () => { keys++; return key; });
  const pending = session.submit(() => new Promise(done => { resolve = done; }), true);
  await assert.rejects(session.submit(async () => ({outcome: 'ACCEPTED'}), true));
  resolve({outcome: 'ACCEPTED', acceptedAt: '2026-12-11T06:00:00Z'});
  await pending;
  assert.equal(keys, 1);
  assert.equal(session.complete, true);
});

test('synthetic adapter refuses tampering and different-key second agreement', async () => {
  const offer = syntheticOffer();
  const adapter = syntheticAcceptance(offer);
  const body = acceptanceBody(offer, true, key);
  assert.equal((await adapter({...body, offerDigest: 'b'.repeat(64)}, false)).outcome, 'TERMS_CHANGED_OR_TAMPERED');
  assert.equal((await adapter({...body, termsSha256: 'b'.repeat(64)}, false)).outcome, 'TERMS_CHANGED_OR_TAMPERED');
  assert.equal((await adapter({...body, termsSha256: undefined}, false)).outcome, 'TERMS_CHANGED_OR_TAMPERED');
  assert.equal((await adapter(body, false)).outcome, 'ACCEPTED');
  assert.equal((await adapter({...body, termsSha256: 'b'.repeat(64)}, false)).outcome, 'TERMS_CHANGED_OR_TAMPERED');
  assert.equal((await adapter({...body, idempotencyKey: '00000000-0000-4000-8000-000000000002'}, false)).outcome, 'ALREADY_ACCEPTED');
});

test('empty and unavailable fixtures do not manufacture offers', () => {
  for (const state of ['EMPTY', 'UNAVAILABLE']) {
    assert.equal(syntheticOffer('PHP', state), null);
    assert.ok(agreementProblem(null, true));
  }
});

test('default entrypoint, CSP and rendering never connect to APIs or expose production navigation', () => {
  const root = new URL('../frontend/quotation-preview/', import.meta.url);
  const html = readFileSync(new URL('index.html', root), 'utf8');
  const main = readFileSync(new URL('main.mjs', root), 'utf8');
  assert.match(html, /id="preview" hidden/);
  assert.match(html, /connect-src 'none'/);
  assert.match(html, /form-action 'none'/);
  assert.match(html, /<button disabled>Issuance disabled/);
  assert.doesNotMatch(html, /id="consent"[^>]*checked/);
  assert.match(main, /if \(previewEnabled\(new URL\(location.href\)\)\)/);
  assert.match(main, /await import\('\.\/fixtures\.mjs'\)/);
  assert.match(main, /node\.textContent = text/);
  assert.match(main, /JSON\.stringify\(value\.terms, null, 2\)/);
  assert.match(main, /'Terms SHA-256: ' \+ value\.termsSha256/);
  assert.match(main, /agreementProblem\(offer, true\) \?\? 'Review the exact terms/);
  assert.match(main, /'currency'\)\.disabled = pending \|\| submitting/);
  assert.match(main, /'scenario'\)\.disabled = pending \|\| submitting/);
  for (const file of ['index.html', 'main.mjs', 'model.mjs', 'fixtures.mjs'])
    assert.doesNotMatch(readFileSync(new URL(file, root), 'utf8'), /fetch\s*\(|XMLHttpRequest|WebSocket|sendBeacon|localStorage|sessionStorage|innerHTML|https:\/\/|\/api\//);
});
