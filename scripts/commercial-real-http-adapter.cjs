'use strict';
// Fictional end-to-end adapter exercise. The only fetch transport is a bounded stdio
// pipe to ASP.NET TestServer; no network access or checkout navigation.
const assert = require('node:assert/strict');
const { createHash, randomUUID } = require('node:crypto');
const readline = require('node:readline');
const q = require('../frontend/public/commercial-quotes.js');
const [quoteId, advertiserId] = process.argv.slice(2);
const rl = readline.createInterface({ input: process.stdin, terminal: false });
const lines = rl[Symbol.asyncIterator]();
async function exchange(message) {
  process.stdout.write(JSON.stringify(message) + '\n');
  const next = await lines.next();
  if (next.done) throw Error('Fixture transport closed');
  return JSON.parse(next.value);
}
function adapter(actor) {
  return q.createAdapter({ advertiserId, fetchImpl: async (path, options) => {
    const r = await exchange({ kind: 'http', actor, path, method: options.method,
      csrf: options.headers['X-CSRF-TOKEN'] ?? null, body: options.body ?? null });
    return { status: r.status, ok: r.status >= 200 && r.status < 300, json: async () => JSON.parse(r.body) };
  } });
}
async function main() {
  const staff = adapter('staff'), retry = adapter('retry'), customer = adapter('customer');
  const input = { quoteId, marginBasisPoints: 0, taxJurisdiction: 'PH', taxBasisPoints: 1200,
    taxSourceReference: 'FICTIONAL PH VAT reference (test only)', taxVerified: true, validDays: 14, commissionBasisPoints: 2250 };
  const preview = await staff.preview(input);
  assert.equal(preview.issuable, true);
  assert.equal(preview.commission.requestedBasisPoints, 2250);
  assert.ok(preview.commission.creatorMinor >= 15000);
  assert.equal(preview.termsSha256, createHash('sha256').update(preview.termsJson, 'utf8').digest('hex'));
  const request = { ...input, previewSha256: preview.previewSha256, idempotencyKey: randomUUID(), termsReviewed: true };
  const issued = await staff.issue(request);
  assert.equal(issued.replay, false);
  assert.equal(issued.amountMinor, preview.totalMinor);
  const repeated = await retry.issue(request);
  assert.equal(repeated.replay, true);
  assert.equal(repeated.offerId, issued.offerId);
  await assert.rejects(retry.issue({ ...request, commissionBasisPoints: 2500 }), { code: 'IDEMPOTENCY_KEY_REUSED' });
  await assert.rejects(staff.issue({ ...request, idempotencyKey: randomUUID() }), { code: 'PREVIEW_CHANGED' });
  const offer = (await customer.list()).find(o => o.offerId === issued.offerId);
  assert.ok(offer);
  assert.equal(offer.termsSha256, preview.termsSha256);
  assert.equal(offer.amountMinor, preview.totalMinor);
  assert.equal(offer.state, 'AWAITING_ACCEPTANCE');
  await assert.rejects(customer.checkout(offer), { message: 'Accept the exact quotation before requesting payment instructions.' });
  const accepted = await customer.accept(q.acceptanceBody(offer, randomUUID()));
  assert.equal(accepted.offer.state, 'ACCEPTED');
  const refreshed = (await customer.list()).find(o => o.offerId === issued.offerId);
  const checkout = await customer.checkout(refreshed);
  assert.equal(checkout.attempt, 1);
  assert.ok(checkout.checkoutUrl.startsWith('https://checkout.stripe.com/c/pay/cs_test_'));
  // Do not navigate; this only changes the fake provider within TestServer's process.
  assert.equal((await exchange({ kind: 'pay', offerId: issued.offerId })).ok, true);
  assert.deepEqual((await staff.reconcile({ offerId: issued.offerId })).recorded, ['MATCHED']);
  const order = (await staff.orders()).items.find(o => o.offerId === issued.offerId);
  assert.ok(order);
  assert.ok(order.payment.observations.includes('MATCHED'));
  const settled = (await customer.list()).find(o => o.offerId === issued.offerId);
  assert.ok(settled);
  assert.equal(settled.capabilities.startCheckout, false);
  assert.equal(settled.capabilities.resumeCheckout, false);
  await assert.rejects(customer.checkout(settled), { message: 'The service has not authorized checkout. Follow the recorded next step or ask ALPHA for payment review.' });
  process.stdout.write(JSON.stringify({ kind: 'done', offerId: issued.offerId }) + '\n');
}
main().catch(error => {
  // Do not emit response bodies, credentials or CSRF tokens.
  console.error('Adapter fixture failed: ' + (error.code || error.message));
  process.exitCode = 1;
}).finally(() => rl.close());
