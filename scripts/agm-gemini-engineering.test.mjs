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
