import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync, readFileSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { advise, readEngineeringReceipt, buildPacket, engineeringWorkloadToken, engineeringAudience, saveHandoff } from './agm-gemini-engineering.mjs';

const correlation = '62b577c9-d92b-4fb8-81f7-84233b4a58d2';
const recommendationPermit = 'a2b577c9-d92b-4fb8-81f7-84233b4a58d2';
const reviewPermit = 'b2b577c9-d92b-4fb8-81f7-84233b4a58d2';
const repository = 'example/bliss';
const baseSha = 'a'.repeat(40);
const originalHead = 'b'.repeat(40);
const resultHead = 'c'.repeat(40);
const pull = head => ({ number: 42, state: 'open', base: { sha: baseSha,
  repo: { full_name: repository } }, head: { sha: head } });

test('recommendation and exact-commit CI review share evidence and correlation', async t => {
  const directory = mkdtempSync(join(tmpdir(), 'agm-gemini-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const path = join(directory, 'recommendation.json');
  const start = buildPacket(['recommend', correlation, repository, '42'], endpoint => endpoint.includes('/check-runs')
    ? { total_count: 1, check_runs: [{ name: 'focused-tests', id: 9, status: 'completed', conclusion: 'failure', head_sha: originalHead }] }
    : pull(originalHead));
  const initial = JSON.parse(start.evidence);
  assert.equal(initial.checks[0].conclusion, 'failure');
  assert.equal(initial.pull.source, 'https://github.com/example/bliss/pull/42');
  assert.ok(Number.isFinite(Date.parse(initial.observedAt)));
  assert.equal(initial.checksTruncated, false);
  assert.throws(() => buildPacket(['recommend', correlation, repository, '42'], endpoint => endpoint.includes('/check-runs')
    ? { check_runs: [{ name: 'focused-tests', head_sha: resultHead }] }
    : pull(originalHead)), /Invalid initial CI provenance/);

  let calls = 0;
  function stub(packet, permit, advice) {
    return async (url, request) => {
      calls++;
      assert.equal(url.href, 'https://bliss.example/api/internal/gemini-second-opinion/advise');
      assert.equal(request.redirect, 'error');
      assert.deepEqual(JSON.parse(request.body), { authorizationId: permit, topic: packet.topic,
        evidenceSha256: packet.evidenceSha256 });
      return Response.json({ executionAuthorized: false, receipt: { id: permit, topic: packet.topic,
        status: 'ANSWERED', providerResponseId: `fixture-${calls}`, evidenceSha256: packet.evidenceSha256, advice } });
    };
  }
  const receipt = await advise('https://bliss.example', 'fixture-token', recommendationPermit, start,
    stub(start, recommendationPermit, 'Run the focused engineering tests.'));
  writeFileSync(path, JSON.stringify({ packet: start, receipt }));
  const args = ['review', correlation, repository, '42', path, 'focused-tests'];
  const readChecks = head => endpoint => endpoint.includes('/check-runs')
    ? { check_runs: [{ name: 'focused-tests', id: 10, conclusion: 'success', head_sha: head }] }
    : pull(resultHead);
  assert.throws(() => buildPacket(args, readChecks(originalHead)), /Required check missing or unsuccessful/);
  assert.throws(() => buildPacket(['review', correlation, repository, '43', path, 'focused-tests'], endpoint => ({
    ...pull(resultHead), number: 43
  })), /Recommendation belongs to another engineering cycle/);
  const factoryPath = join(directory, 'factory-receipt.json');
  const factory = { mission_id: 'held-discoveries-PH-advertiser_scout',
    job_id: '10000000-0000-4000-8000-000000000001',
    run_id: '10000000-0000-4000-8000-000000000002',
    receipt_id: '10000000-0000-4000-8000-000000000003',
    evidence_sha256: 'd'.repeat(64) };
  const factoryArgs = ['review-factory', correlation, repository, '42', path, factoryPath, 'focused-tests'];
  writeFileSync(factoryPath, JSON.stringify(factory));
  const linked = buildPacket(factoryArgs, readChecks(resultHead));
  assert.deepEqual(JSON.parse(linked.evidence).factoryReceipt, factory);
  assert.throws(() => buildPacket(factoryArgs, readChecks(originalHead)), /Required check missing or unsuccessful/);
  writeFileSync(factoryPath, JSON.stringify({ ...factory, merchant: 'not permitted' }));
  assert.throws(() => buildPacket(factoryArgs, readChecks(resultHead)), /Invalid Factory receipt reference/);
  writeFileSync(factoryPath, JSON.stringify({ ...factory, evidence_sha256: 'invalid' }));
  assert.throws(() => buildPacket(factoryArgs, readChecks(resultHead)), /Invalid Factory receipt reference/);
  const result = buildPacket(args, readChecks(resultHead));
  const evidence = JSON.parse(result.evidence);
  assert.equal(evidence.correlationId, correlation);
  assert.equal(evidence.pull.headSha, resultHead);
  assert.equal(evidence.recommendation.receiptId, recommendationPermit);
  assert.equal(evidence.recommendation.originalHeadSha, originalHead);
  assert.equal(evidence.recommendation.originalObservedAt, initial.observedAt);
  const review = await advise('https://bliss.example', 'fixture-token', reviewPermit, result,
    stub(result, reviewPermit, 'The required check passed for the reported commit.'));
  assert.equal(review.evidenceSha256, result.evidenceSha256);
  await assert.rejects(advise('https://bliss.example', 'fixture-token', reviewPermit,
    { ...result, evidence: result.evidence + ' ' }, stub(result, reviewPermit, 'unused')), /invalid permit or evidence/);
  assert.equal(calls, 2);
});

test('engineering workload token uses separate audience and pinned identity origins', async () => {
  const env = {
    ACTIONS_ID_TOKEN_REQUEST_URL: 'https://pipelines.actions.githubusercontent.com/token?api-version=2.0',
    ACTIONS_ID_TOKEN_REQUEST_TOKEN: 'fixture-only'
  };
  let calls = 0;
  const stub = async (url, options) => {
    calls++;
    assert.equal(url.searchParams.get('audience'), engineeringAudience);
    assert.equal(options.redirect, 'error');
    assert.equal(options.headers.authorization, 'Bearer fixture-only');
    return Response.json({ value: 'header.claims.signature' });
  };
  assert.equal(await engineeringWorkloadToken(env, stub), 'header.claims.signature');
  for (const origin of ['https://pipelines.actions.githubusercontent.com.evil.example/token',
    'http://pipelines.actions.githubusercontent.com/token', 'https://user@pipelines.actions.githubusercontent.com/token',
    'https://pipelines.actions.githubusercontent.com:444/token']) {
    await assert.rejects(engineeringWorkloadToken({ ...env, ACTIONS_ID_TOKEN_REQUEST_URL: origin }, stub), /origin not allowed/);
  }
  await assert.rejects(engineeringWorkloadToken({}, stub), /unavailable/);
  await assert.rejects(engineeringWorkloadToken(env, async () => Response.json({ value: 'invalid-token' })), /Invalid GitHub/);
  assert.equal(calls, 1);
});

test('machine recovery reads the exact persisted answer without a provider request', async () => {
  const packet = buildPacket(['recommend', correlation, repository, '42'], endpoint =>
    endpoint.includes('/check-runs') ? { check_runs: [] } : pull(originalHead));
  const receipt = { id: recommendationPermit, topic: packet.topic,
    evidenceSha256: packet.evidenceSha256, status: 'ANSWERED',
    providerResponseId: 'fixture-response', advice: 'Review the evidence.' };
  let calls = 0;
  const stub = async (url, request) => {
    calls++;
    assert.equal(url.href, 'https://bliss.example/api/internal/gemini-second-opinion/receipt');
    assert.equal(request.method, 'GET');
    assert.equal(request.body, undefined);
    return Response.json({ receipt, executionAuthorized: false, providerCall: false });
  };
  assert.deepEqual(await readEngineeringReceipt('https://bliss.example', 'fixture-token', recommendationPermit, packet, stub), receipt);
  await assert.rejects(readEngineeringReceipt('https://bliss.example', 'fixture-token', reviewPermit, packet, stub), /No matching answered receipt/);
  await assert.rejects(readEngineeringReceipt('https://bliss.example', 'fixture-token', recommendationPermit, packet,
    async () => Response.json({ receipt, executionAuthorized: false, providerCall: true })), /No matching answered receipt/);
  assert.equal(calls, 2);
});

test('private handoff persists exact bytes and refuses duplicate dispatch before invoking producer', async t => {
  const directory = mkdtempSync(join(tmpdir(), 'agm-handoff-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const path = join(directory, 'receipt.json');
  const data = { packet: { evidence: '{"example":true}' }, receipt: { advice: 'private fixture' } };
  let calls = 0;
  assert.deepEqual(await saveHandoff(path, async () => { calls++; return data; }), data);
  assert.deepEqual(JSON.parse(readFileSync(path, 'utf8')), data);
  if (process.platform !== 'win32') assert.equal(statSync(path).mode & 0o077, 0);
  await assert.rejects(saveHandoff(path, async () => { calls++; return {}; }), { code: 'EEXIST' });
  assert.equal(calls, 1);
  const interrupted = join(directory, 'interrupted.json');
  await assert.rejects(saveHandoff(interrupted, async () => { throw new Error('response lost'); }), /response lost/);
  assert.equal(statSync(interrupted).size, 0);
  await assert.rejects(saveHandoff(interrupted, async () => { calls++; return {}; }), { code: 'EEXIST' });
  assert.equal(calls, 1);
  const recovered = join(directory, 'recovered.json');
  await saveHandoff(recovered, async () => data);
  assert.deepEqual(JSON.parse(readFileSync(recovered, 'utf8')), data);
});

// ---- Source-grounded check dispositions (Factory Issue #383, AGM-MCIOI-013 #15) ----
// Gemini's first recommendation (receipt c5e8f144) read intentionally mode-gated skips as defects.
// The workflow below has the same job structure as Factory .github/workflows/gemini-engineering-review.yml.
import { checkContextReader, workflowJobs, DISPOSITIONS } from './agm-gemini-engineering.mjs';
import { createHash } from 'node:crypto';
const gatedWorkflow = `name: ALPHA Gemini engineering review
on:
  pull_request:
    branches: [main]
  workflow_dispatch:
    inputs:
      mode:
        type: choice
jobs:
  offline:
    runs-on: ubuntu-latest
    steps:
      - run: node --test
  export:
    needs: offline
    if: >-
      github.event_name == 'workflow_dispatch' && inputs.mode == 'export' &&
      github.ref == 'refs/heads/main'
    runs-on: ubuntu-latest
  prepare:
    needs: offline
    if: >-
      github.event_name == 'workflow_dispatch' && inputs.mode == 'prepare' &&
      github.ref == 'refs/heads/main'
  dispatch:
    needs: offline
    if: >-
      github.event_name == 'workflow_dispatch' &&
      (inputs.mode == 'read' || (inputs.mode == 'dispatch' && github.run_attempt == 1)) &&
      github.ref == 'refs/heads/main'
  publish:
    needs: dispatch
    runs-on: ubuntu-latest
  either:
    if: github.event_name == 'workflow_dispatch' && inputs.mode == 'x' || github.event_name == 'push'
  rescue:
    needs: dispatch
    if: always()
  labelled:
    name: Labelled Job
    if: \${{ github.event_name == 'workflow_dispatch' && inputs.mode == 'y' }}
`;
const workflowPath = '.github/workflows/gemini-engineering-review.yml';
function contextGitHub({ event = 'push', runHead = originalHead, runs, source = gatedWorkflow, contentsError = false } = {}) {
  const calls = [];
  const read = path => {
    calls.push(path);
    if (path.includes('/check-runs')) return { total_count: runs.length, check_runs: runs };
    if (path.includes('/actions/runs?check_suite_id='))
      return { workflow_runs: [{ head_sha: runHead, event, path: workflowPath }] };
    if (path.includes('/contents/')) {
      if (contentsError) throw new Error('403 resource not accessible');
      assert.ok(path.endsWith(`?ref=${originalHead}`), 'workflow source read at the reviewed head');
      return { encoding: 'base64', content: Buffer.from(source).toString('base64') };
    }
    return pull(originalHead);
  };
  read.calls = calls;
  return read;
}
const check = (name, conclusion, extra = {}) => ({ name, id: name.length, status: 'completed', conclusion,
  head_sha: originalHead, app: { slug: 'github-actions' }, check_suite: { id: 77 }, ...extra });
const evidenceOf = packet => JSON.parse(packet.evidence);

test('push run (executed revision = reviewed head): mode-gated skips are labelled intentional, raw conclusions kept', () => {
  const runs = [check('offline', 'success'), check('export', 'skipped'), check('prepare', 'skipped'),
    check('dispatch', 'skipped'), check('publish', 'skipped')];
  const gh = contextGitHub({ runs });
  const packet = buildPacket(['recommend', correlation, repository, '42'], gh);
  const evidence = evidenceOf(packet);
  assert.deepEqual(evidence.checks.map(c => [c.name, c.conclusion, c.disposition]), [
    ['offline', 'success', 'PASSED'], ['export', 'skipped', 'INTENTIONAL_EVENT_GATE'],
    ['prepare', 'skipped', 'INTENTIONAL_EVENT_GATE'], ['dispatch', 'skipped', 'INTENTIONAL_EVENT_GATE'],
    ['publish', 'skipped', 'INTENTIONAL_EVENT_GATE']]);
  assert.equal(evidence.checks[1].event, 'push');
  assert.equal(evidence.checks[1].workflow, workflowPath);
  assert.match(evidence.dispositionLegend, /by design, not a defect/);
  // Canonical hashing and the Bliss size bound are unchanged.
  assert.equal(packet.evidenceSha256, createHash('sha256').update(packet.evidence).digest('hex'));
  assert.ok(Buffer.byteLength(packet.evidence) <= 4000);
  // One workflow-run lookup per suite and one source read per workflow file.
  assert.equal(gh.calls.filter(p => p.includes('/actions/runs?')).length, 1);
  assert.equal(gh.calls.filter(p => p.includes('/contents/')).length, 1);
  assert.ok(evidence.checks.every(c => DISPOSITIONS.includes(c.disposition)));
});

test('genuine failures stay FAILED and need no extra GitHub reads', () => {
  const runs = ['failure', 'timed_out', 'cancelled', 'action_required', 'startup_failure', 'stale']
    .map((conclusion, i) => check('job' + i, conclusion));
  const gh = contextGitHub({ runs: [...runs, { ...check('lint', 'neutral') }, { ...check('slow', null), status: 'in_progress' }] });
  const evidence = evidenceOf(buildPacket(['recommend', correlation, repository, '42'], gh));
  assert.deepEqual(evidence.checks.map(c => c.disposition),
    ['FAILED', 'FAILED', 'FAILED', 'FAILED', 'FAILED', 'FAILED', 'NEUTRAL', 'PENDING']);
  assert.deepEqual(evidence.checks.map(c => c.conclusion).slice(0, 3), ['failure', 'timed_out', 'cancelled']);
  assert.equal(gh.calls.filter(p => p.includes('/actions/') || p.includes('/contents/')).length, 0);
});

test('ambiguous metadata is never presented as intentional', () => {
  const classify = (run, options = {}) => checkContextReader(repository, originalHead, contextGitHub({ runs: [], ...options }))(run);
  assert.deepEqual(classify(check('export', 'skipped', { check_suite: undefined })),
    { disposition: 'SKIPPED_UNEXPLAINED', reason: 'NO_CHECK_SUITE' });
  assert.equal(classify(check('export', 'skipped'), { runHead: resultHead }).reason, 'WORKFLOW_RUN_UNVERIFIED');
  assert.equal(classify(check('export', 'skipped'), { contentsError: true }).reason, 'JOB_NOT_RESOLVED');
  assert.equal(classify(check('missing-job', 'skipped')).reason, 'JOB_NOT_RESOLVED');
  assert.equal(classify(check('either', 'skipped')).reason, 'NO_EVENT_GATE', 'top-level || makes the gate optional');
  assert.equal(classify(check('rescue', 'skipped')).reason, 'NO_EVENT_GATE', 'always() can run after skipped needs');
  assert.equal(classify(check('offline', 'skipped')).reason, 'NO_EVENT_GATE');
  assert.equal(classify(check('Labelled Job', 'skipped')).disposition, 'INTENTIONAL_EVENT_GATE', 'job name: and ${{ }} if');
  const duplicate = gatedWorkflow.replace('  rescue:\n', '  rescue:\n    name: export\n');
  assert.equal(classify(check('export', 'skipped'), { source: duplicate }).reason, 'JOB_NOT_RESOLVED');
  assert.equal(classify(check('export', 'skipped'), { source: 'on: push\n' }).reason, 'JOB_NOT_RESOLVED');
  const twoRuns = path => path.includes('/actions/runs?') ? { workflow_runs: [{}, {}] } : null;
  assert.equal(checkContextReader(repository, originalHead, twoRuns)(check('export', 'skipped')).reason, 'WORKFLOW_RUN_UNVERIFIED');
  assert.equal(classify(check('export', 'mystery')).reason, 'UNRECOGNIZED_CONCLUSION');
});

test('non-PR checks: dispatch-run skips are unexplained, push-run skips gated, external checks labelled', () => {
  assert.equal(checkContextReader(repository, originalHead, contextGitHub({ runs: [], event: 'workflow_dispatch' }))(check('export', 'skipped')).reason,
    'NO_EVENT_GATE', 'a skip inside a workflow_dispatch run is not explained by the event gate');
  assert.equal(checkContextReader(repository, originalHead, contextGitHub({ runs: [], event: 'push' }))(check('export', 'skipped')).disposition,
    'INTENTIONAL_EVENT_GATE');
  assert.deepEqual(checkContextReader(repository, originalHead, contextGitHub({ runs: [] }))(check('vercel', 'skipped', { app: { slug: 'vercel' } })),
    { disposition: 'EXTERNAL_CHECK' });
  assert.deepEqual([...workflowJobs(gatedWorkflow).keys()], ['offline', 'export', 'prepare', 'dispatch', 'publish', 'either', 'rescue', 'labelled']);
});

test('result review still binds a dispositioned recommendation, and older packets remain reviewable', () => {
  const runs = [check('offline', 'success'), check('export', 'skipped')];
  const start = buildPacket(['recommend', correlation, repository, '42'], contextGitHub({ runs }));
  const directory = mkdtempSync(join(tmpdir(), 'agm-gemini-disp-'));
  try {
    const handoff = join(directory, 'handoff.json');
    for (const packet of [start, { ...start, evidence: JSON.stringify({ ...evidenceOf(start), checks: [{ name: 'offline', id: 1, status: 'completed', conclusion: 'success' }], dispositionLegend: undefined }) }]) {
      packet.evidenceSha256 = createHash('sha256').update(packet.evidence).digest('hex');
      writeFileSync(handoff, JSON.stringify({ packet, receipt: { id: recommendationPermit, topic: packet.topic, status: 'ANSWERED',
        providerResponseId: 'fixture', evidenceSha256: packet.evidenceSha256, advice: 'Keep the gate.' } }));
      const review = buildPacket(['review', correlation, repository, '42', handoff, 'offline'],
        path => path.includes('/check-runs') ? { check_runs: [check('offline', 'success')] } : pull(originalHead));
      assert.equal(review.topic, 'ENGINEERING_RESULT_REVIEW');
      assert.equal(evidenceOf(review).recommendation.evidenceSha256, packet.evidenceSha256);
      rmSync(handoff);
    }
  } finally { rmSync(directory, { recursive: true, force: true }); }
});

// Devin 7409255055: pull_request runs execute refs/pull/N/merge, so a gate present at the PR head may be gone
// from the file that actually ran. GitHub records no merge revision on the run, so no PR-run skip is proven.
test('executed-source provenance: pull_request skips are never proven from the head file', () => {
  const classify = (event, source = gatedWorkflow) =>
    checkContextReader(repository, originalHead, contextGitHub({ runs: [], event, source }))(check('export', 'skipped'));
  // Base removed the gate after the branch was cut: the head file still shows it, so this must not be intentional.
  assert.deepEqual(classify('pull_request'), { event: 'pull_request', workflow: workflowPath,
    disposition: 'SKIPPED_UNEXPLAINED', reason: 'EXECUTED_SOURCE_UNVERIFIED', headFileEventGate: true });
  // Base added a gate the head file lacks: still unexplained, and the hint says the head file has no gate.
  const ungated = gatedWorkflow.replace("github.event_name == 'workflow_dispatch' && inputs.mode == 'export' &&", "inputs.mode == 'export' &&");
  assert.deepEqual(classify('pull_request', ungated), { event: 'pull_request', workflow: workflowPath,
    disposition: 'SKIPPED_UNEXPLAINED', reason: 'EXECUTED_SOURCE_UNVERIFIED', headFileEventGate: false });
  // pull_request_target executes the base branch file.
  assert.equal(classify('pull_request_target').reason, 'EXECUTED_SOURCE_UNVERIFIED');
  // The same job on a run whose executed revision is the reviewed head is proven either way.
  assert.equal(classify('push').disposition, 'INTENTIONAL_EVENT_GATE');
  assert.equal(classify('push', ungated).reason, 'NO_EVENT_GATE');
  // Missing provenance: an unreadable or unresolved file gives no hint and no proof.
  const missing = checkContextReader(repository, originalHead, contextGitHub({ runs: [], event: 'pull_request', contentsError: true }))(check('export', 'skipped'));
  assert.deepEqual([missing.disposition, missing.reason, missing.headFileEventGate], ['SKIPPED_UNEXPLAINED', 'EXECUTED_SOURCE_UNVERIFIED', false]);
  const noEvent = path => path.includes('/actions/runs?') ? { workflow_runs: [{ head_sha: originalHead, path: workflowPath }] } : null;
  assert.equal(checkContextReader(repository, originalHead, noEvent)(check('export', 'skipped')).reason, 'WORKFLOW_RUN_UNVERIFIED');
  // In a whole packet the legend explains that the hint is not proof.
  const packet = buildPacket(['recommend', correlation, repository, '42'],
    contextGitHub({ runs: [check('offline', 'success'), check('export', 'skipped')], event: 'pull_request' }));
  const evidence = evidenceOf(packet);
  assert.equal(evidence.checks[1].disposition, 'SKIPPED_UNEXPLAINED');
  assert.ok(!evidence.checks.some(c => c.disposition === 'INTENTIONAL_EVENT_GATE'));
  assert.match(evidence.dispositionLegend, /not proof/);
  assert.ok(Buffer.byteLength(packet.evidence) <= 4000);
});

test('executed-source provenance: only push is positive proof; unknown and future events stay unverified', () => {
  const classify = event =>
    checkContextReader(repository, originalHead, contextGitHub({ runs: [], event, source: gatedWorkflow }))(check('export', 'skipped'));
  // Real events that execute a revision other than (or not provably equal to) the head file, plus invented ones.
  for (const event of ['merge_group', 'workflow_run', 'schedule', 'repository_dispatch', 'release', 'issue_comment',
    'pull_request_review', 'dynamic', 'some_future_event', 'PUSH', 'push ', '']) {
    const result = classify(event);
    assert.equal(result.disposition, 'SKIPPED_UNEXPLAINED', event);
    assert.equal(result.reason, 'EXECUTED_SOURCE_UNVERIFIED', event);
    assert.equal(result.headFileEventGate, true, event);
  }
  // The positive path is exactly push; workflow_dispatch keeps its existing outcome and can never prove a gate.
  assert.equal(classify('push').disposition, 'INTENTIONAL_EVENT_GATE');
  assert.deepEqual([classify('workflow_dispatch').disposition, classify('workflow_dispatch').reason], ['SKIPPED_UNEXPLAINED', 'NO_EVENT_GATE']);
  const packet = buildPacket(['recommend', correlation, repository, '42'],
    contextGitHub({ runs: [check('offline', 'success'), check('export', 'skipped')], event: 'some_future_event' }));
  assert.ok(!evidenceOf(packet).checks.some(c => c.disposition === 'INTENTIONAL_EVENT_GATE'));
  assert.match(evidenceOf(packet).dispositionLegend, /only push runs are proven/);
});

test('refusals surface only allowlisted Bliss codes, never raw bodies', async () => {
  const packet = buildPacket(['recommend', correlation, repository, '42'], endpoint =>
    endpoint.includes('/check-runs') ? { check_runs: [] } : pull(originalHead));
  const refuse = (status, body) => async () => typeof body === 'string'
    ? new Response(body, { status }) : Response.json(body, { status });
  const call = stub => advise('https://bliss.example', 'fixture-token', recommendationPermit, packet, stub);
  await assert.rejects(call(refuse(409, { error: 'AI_COST_RECONCILIATION_REQUIRED', providerCall: false })),
    { message: 'Bliss advisory returned HTTP 409 (error=AI_COST_RECONCILIATION_REQUIRED providerCall=false)' });
  await assert.rejects(call(refuse(409, { error: 'AI_BUDGET_UNAVAILABLE', reason: 'SHARED_CAPACITY_EXHAUSTED', providerCall: false })),
    { message: 'Bliss advisory returned HTTP 409 (error=AI_BUDGET_UNAVAILABLE reason=SHARED_CAPACITY_EXHAUSTED providerCall=false)' });
  // Free text, secrets-shaped values, oversize and non-JSON bodies are dropped.
  await assert.rejects(call(refuse(409, { error: 'key AIzaSy-leak', advice: 'provider text', providerCall: 'no' })),
    { message: 'Bliss advisory returned HTTP 409' });
  await assert.rejects(call(refuse(502, '<html>upstream secret</html>')), { message: 'Bliss advisory returned HTTP 502' });
  await assert.rejects(call(refuse(409, { error: 'X'.repeat(3000) })), { message: 'Bliss advisory returned HTTP 409' });
  await assert.rejects(call(refuse(409, ['AI_COST_RECONCILIATION_REQUIRED'])), { message: 'Bliss advisory returned HTTP 409' });
  await assert.rejects(readEngineeringReceipt('https://bliss.example', 'fixture-token', recommendationPermit, packet,
    refuse(403, '')), { message: 'Bliss receipt returned HTTP 403' });
});
