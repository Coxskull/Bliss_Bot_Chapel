import {previewEnabled, formatMinor, termsProblem, agreementProblem, createAgreementSession, SYNTHETIC_NOW} from './model.mjs';

if (previewEnabled(new URL(location.href))) {
  const {syntheticOffer, syntheticPreview, syntheticAcceptance} = await import('./fixtures.mjs');
  const $ = id => document.getElementById(id);
  $('disabled').hidden = true;
  $('preview').hidden = false;
  let offer;
  let session;
  let adapter;
  let submitting = false;

  function add(parent, tag, text, className) {
    const node = document.createElement(tag);
    node.textContent = text;
    if (className) node.className = className;
    parent.append(node);
    return node;
  }

  function quote(target, value) {
    target.replaceChildren();
    if (!value) {
      add(target, 'p', $('scenario').value === 'UNAVAILABLE'
        ? 'Synthetic response unavailable. No amount or terms were inferred.' : 'No synthetic offers are available.');
      return;
    }
    add(target, 'h3', value.orderReference);
    add(target, 'p', value.state.replaceAll('_', ' '), 'state');
    add(target, 'p', formatMinor(value.amountMinor, value.currency) ?? 'Amount unavailable', 'amount');
    const details = add(target, 'dl', '');
    const entries = [['Offer version', String(value.offerVersion)], ['Current version', String(value.currentVersion)],
      ['Validity ends (UTC)', value.expiresAt]];
    for (const [label, text] of entries) {
      const group = add(details, 'div', '');
      add(group, 'dt', label);
      add(group, 'dd', text ?? 'Unavailable');
    }
    const problem = termsProblem(value);
    if (problem) { add(target, 'p', problem); return; }
    add(target, 'h3', 'Immutable synthetic terms');
    add(target, 'p', value.terms.scope);
    for (const line of value.terms.lines) add(target, 'p', line.description);
    add(target, 'p', 'Services: ' + formatMinor(value.terms.servicesMinor, value.currency)
      + '; tax: ' + formatMinor(value.terms.taxMinor, value.currency));
    add(target, 'pre', JSON.stringify(value.terms, null, 2));
    add(target, 'p', 'Terms SHA-256: ' + value.termsSha256, 'muted');
    add(target, 'p', 'Integrity: synthetic fixture check only. The server verifies its stored document bytes and HMAC; this browser does not.', 'muted');
    if (value.acceptedAt) add(target, 'p', 'Synthetic agreement recorded at ' + value.acceptedAt);
  }

  function updateAgreement() {
    const pending = session?.pending ?? false;
    const complete = session?.complete ?? false;
    $('accept').disabled = submitting || complete || Boolean(agreementProblem(offer, $('consent').checked, SYNTHETIC_NOW, pending));
    $('accept').textContent = pending ? 'Retry same synthetic request' : 'Simulate agreement';
    $('currency').disabled = pending || submitting;
    $('scenario').disabled = pending || submitting;
    $('lose-response').disabled = pending || complete || submitting;
    $('consent').disabled = complete || submitting || Boolean(termsProblem(offer));
  }

  function reset() {
    offer = syntheticOffer($('currency').value, $('scenario').value);
    session = offer ? createAgreementSession(offer, () => crypto.randomUUID()) : null;
    adapter = offer ? syntheticAcceptance(offer) : null;
    $('consent').checked = false;
    $('lose-response').checked = false;
    $('retry-reference').textContent = '';
    $('staff-quote').replaceChildren();
    $('staff-status').textContent = 'No preview requested.';
    quote($('customer-quote'), offer);
    $('customer-status').textContent = agreementProblem(offer, true) ?? 'Review the exact terms and explicitly agree first.';
    updateAgreement();
  }

  for (const audience of ['staff', 'customer']) $('' + audience + '-view').addEventListener('click', () => {
    for (const name of ['staff', 'customer']) {
      $(name).hidden = name !== audience;
      $(name + '-view').setAttribute('aria-pressed', String(name === audience));
    }
  });
  for (const id of ['currency', 'scenario']) $(id).addEventListener('change', reset);
  $('consent').addEventListener('change', updateAgreement);
  $('preview-form').addEventListener('submit', event => {
    event.preventDefault();
    if (session?.pending) { $('staff-status').textContent = 'Resolve the pending synthetic agreement with the same request first.'; return; }
    const result = syntheticPreview(offer, {marginBasisPoints: Number($('margin').value),
      taxBasisPoints: Number($('tax').value), validDays: Number($('valid-days').value)});
    quote($('staff-quote'), result.offer);
    $('staff-status').textContent = result.missing.length ? result.missing.join(' ')
      : termsProblem(result.offer) ?? 'Synthetic preview ready. Actual issuance remains disabled.';
  });
  $('accept').addEventListener('click', async () => {
    if ($('accept').disabled || !session) return;
    submitting = true;
    updateAgreement();
    try {
      const result = await session.submit(adapter, $('consent').checked, $('lose-response').checked);
      $('retry-reference').textContent = 'Synthetic retry key: ' + session.body.idempotencyKey;
      if (session.complete) {
        offer = {...offer, state: 'ACCEPTED', acceptedAt: result.acceptedAt};
        quote($('customer-quote'), offer);
        $('customer-status').textContent = (result.outcome === 'REPLAYED' ? 'Same request replayed.' : 'Synthetic agreement recorded.')
          + ' No payment initiated.';
      } else $('customer-status').textContent = result.outcome === 'UNKNOWN'
        ? 'Outcome unknown. Keep this offer and retry the same request; do not start another agreement.'
        : result.reason ?? 'Synthetic request refused: ' + result.outcome;
    } catch (error) { $('customer-status').textContent = error.message; }
    finally { submitting = false; updateAgreement(); }
  });
  reset();
}
