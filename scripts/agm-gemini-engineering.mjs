import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const recommendation = 'ENGINEERING_RECOMMENDATION';
const resultReview = 'ENGINEERING_RESULT_REVIEW';
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
const sha = /^[0-9a-f]{40}$/;
const digest = text => createHash('sha256').update(text).digest('hex');

export function snapshot(topic, correlationId, facts) {
  if (!uuid.test(correlationId)) throw new Error('Invalid correlation ID');
  const evidence = JSON.stringify({ ...facts, correlationId, observedAt: new Date().toISOString() });
  if (Buffer.byteLength(evidence) > 4000) throw new Error('Evidence exceeds Bliss limit');
  return { topic, evidence, evidenceSha256: digest(evidence) };
}

export async function advise(baseUrl, token, permit, packet, fetcher = fetch) {
  const url = new URL(baseUrl);
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash)
    throw new Error('Use the trusted HTTPS Bliss origin');
  if (!token || !uuid.test(permit) || ![recommendation, resultReview].includes(packet.topic)
      || digest(packet.evidence) !== packet.evidenceSha256)
    throw new Error('Missing credentials or invalid permit or evidence packet');
  const response = await fetcher(new URL('/api/internal/gemini-second-opinion/advise', url), {
    method: 'POST',
    redirect: 'error',
    signal: AbortSignal.timeout(45000),
    headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' },
    body: JSON.stringify({ authorizationId: permit, topic: packet.topic, evidenceSha256: packet.evidenceSha256 })
  });
  if (!response.ok) throw new Error(`Bliss advisory returned HTTP ${response.status}`);
  const { receipt, executionAuthorized } = await response.json();
  if (executionAuthorized !== false || receipt?.id !== permit || receipt.topic !== packet.topic
      || receipt.evidenceSha256 !== packet.evidenceSha256 || receipt.status !== 'ANSWERED'
      || !receipt.providerResponseId || !receipt.advice)
    throw new Error('No matching answered Gemini receipt. Reconcile before any new dispatch.');
  return receipt;
}

function github(path) {
  return JSON.parse(execFileSync('gh', ['api', path], { encoding: 'utf8', timeout: 20000 }));
}

function pullEvidence(repository, number, readGitHub) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository) || !/^[1-9][0-9]{0,8}$/.test(number))
    throw new Error('Specify the existing repository and pull request number');
  const pr = readGitHub(`repos/${repository}/pulls/${number}`);
  if (pr.number !== Number(number) || pr.base.repo.full_name.toLowerCase() !== repository.toLowerCase()
      || !sha.test(pr.base.sha) || !sha.test(pr.head.sha))
    throw new Error('Invalid pull request provenance');
  return { repository: pr.base.repo.full_name, pullRequest: pr.number,
    baseSha: pr.base.sha, headSha: pr.head.sha, state: pr.merged ? 'merged' : pr.state,
    source: `https://github.com/${pr.base.repo.full_name}/pull/${pr.number}` };
}

export function buildPacket([phase, correlationId, repository, number, ...extra], readGitHub = github) {
  const pull = pullEvidence(repository, number, readGitHub);
  if (phase === 'recommend' && extra.length === 0) {
    const { check_runs: runs, total_count: total } = readGitHub(`repos/${repository}/commits/${pull.headSha}/check-runs?per_page=100`);
    if (!Array.isArray(runs) || runs.some(run => run.head_sha !== pull.headSha))
      throw new Error('Invalid initial CI provenance');
    // Bounded metadata only: no logs, diffs, credentials or untrusted free-form text.
    const checks = runs.slice(0, 12).map(run => ({ name: String(run.name).slice(0, 100), id: run.id,
      status: run.status ?? null, conclusion: run.conclusion ?? null }));
    return snapshot(recommendation, correlationId, { pull, checks,
      checkCount: total ?? runs.length, checksTruncated: (total ?? runs.length) > checks.length });
  }
  if (phase !== 'review' || extra.length < 2) throw new Error('Review requires a recommendation receipt and required check names');
  const [priorPath, ...required] = extra;
  const { packet: prior, receipt } = JSON.parse(readFileSync(priorPath, 'utf8'));
  if (prior.topic !== recommendation || receipt.topic !== recommendation || receipt.status !== 'ANSWERED'
      || digest(prior.evidence) !== receipt.evidenceSha256 || !uuid.test(receipt.id) || !receipt.providerResponseId)
    throw new Error('Missing bound recommendation receipt');
  const original = JSON.parse(prior.evidence);
  if (original.correlationId !== correlationId || original.pull.repository !== pull.repository
      || original.pull.pullRequest !== pull.pullRequest)
    throw new Error('Recommendation belongs to another engineering cycle');
  if (new Set(required).size !== required.length) throw new Error('Required check names must be distinct');
  const { check_runs: runs } = readGitHub(`repos/${repository}/commits/${pull.headSha}/check-runs?per_page=100`);
  const checks = required.map(name => {
    const matches = runs.filter(run => run.name === name);
    if (matches.length !== 1 || matches[0].head_sha !== pull.headSha || matches[0].conclusion !== 'success')
      throw new Error(`Required check missing or unsuccessful: ${name}`);
    return { name, id: matches[0].id, conclusion: 'success' };
  });
  return snapshot(resultReview, correlationId, { pull, checks, recommendation: {
    receiptId: receipt.id, providerResponseId: receipt.providerResponseId,
    originalHeadSha: original.pull.headSha, originalObservedAt: original.observedAt ?? null,
    evidenceSha256: receipt.evidenceSha256, advice: receipt.advice
  } });
}

async function main([command, ...args]) {
  if (command === 'snapshot') return buildPacket(args);
  if (command === 'advise' && args.length === 2) {
    const [packetPath, permit] = args;
    const packet = JSON.parse(readFileSync(packetPath, 'utf8'));
    return { packet, receipt: await advise(process.env.BLISS_ORIGIN, process.env.BLISS_STAFF_TOKEN, permit, packet) };
  }
  throw new Error('Use snapshot recommend|review or advise with the exact permit');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    console.log(JSON.stringify(await main(process.argv.slice(2)), null, 2));
  } catch (error) {
    // Child process errors can contain private repository output.
    console.error(error.status === undefined ? error.message : 'GitHub evidence read failed');
    process.exitCode = 1;
  }
}
