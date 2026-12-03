import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { advise, buildPacket } from './agm-gemini-engineering.mjs';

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
  const start = buildPacket(['recommend', correlation, repository, '42'], () => pull(originalHead));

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
  const result = buildPacket(args, readChecks(resultHead));
  const evidence = JSON.parse(result.evidence);
  assert.equal(evidence.correlationId, correlation);
  assert.equal(evidence.pull.headSha, resultHead);
  assert.equal(evidence.recommendation.receiptId, recommendationPermit);
  const review = await advise('https://bliss.example', 'fixture-token', reviewPermit, result,
    stub(result, reviewPermit, 'The required check passed for the reported commit.'));
  assert.equal(review.evidenceSha256, result.evidenceSha256);
  await assert.rejects(advise('https://bliss.example', 'fixture-token', reviewPermit,
    { ...result, evidence: result.evidence + ' ' }, stub(result, reviewPermit, 'unused')), /invalid permit or evidence/);
  assert.equal(calls, 2);
});
