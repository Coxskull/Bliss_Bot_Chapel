import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, openSync, writeFileSync, fsyncSync, closeSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const recommendation = 'ENGINEERING_RECOMMENDATION';
const resultReview = 'ENGINEERING_RESULT_REVIEW';
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
const sha = /^[0-9a-f]{40}$/;
const digest = text => createHash('sha256').update(text).digest('hex');

// Bliss refusals carry machine codes such as {"error":"AI_COST_RECONCILIATION_REQUIRED",
// "providerCall":false}. Surface only those allowlisted fields: never raw bodies,
// provider text or anything outside the code pattern.
const code = /^[A-Z][A-Z0-9_]{2,63}$/;
export async function refusalDetail(response) {
  let body;
  try {
    const text = await response.text();
    if (text.length > 2048) return '';
    body = JSON.parse(text);
  } catch { return ''; }
  if (!body || typeof body !== 'object' || Array.isArray(body)) return '';
  const parts = [];
  if (typeof body.error === 'string' && code.test(body.error)) parts.push(`error=${body.error}`);
  if (typeof body.reason === 'string' && code.test(body.reason)) parts.push(`reason=${body.reason}`);
  if (typeof body.providerCall === 'boolean') parts.push(`providerCall=${body.providerCall}`);
  return parts.length ? ` (${parts.join(' ')})` : '';
}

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
  if (!response.ok) throw new Error(`Bliss advisory returned HTTP ${response.status}${await refusalDetail(response)}`);
  const { receipt, executionAuthorized } = await response.json();
  if (executionAuthorized !== false || receipt?.id !== permit || receipt.topic !== packet.topic
      || receipt.evidenceSha256 !== packet.evidenceSha256 || receipt.status !== 'ANSWERED'
      || !receipt.providerResponseId || !receipt.advice)
    throw new Error('No matching answered Gemini receipt. Reconcile before any new dispatch.');
  return receipt;
}

// Recover an already persisted answer after a lost response. Never POST or
// request another generation; only the currently configured permit is readable.
export async function readEngineeringReceipt(baseUrl, token, permit, packet, fetcher = fetch) {
  const url = new URL(baseUrl);
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash)
    throw new Error('Use the trusted HTTPS Bliss origin');
  if (!token || !uuid.test(permit) || ![recommendation, resultReview].includes(packet.topic)
      || digest(packet.evidence) !== packet.evidenceSha256)
    throw new Error('Missing credentials or invalid permit or evidence packet');
  const response = await fetcher(new URL('/api/internal/gemini-second-opinion/receipt', url), {
    method: 'GET', redirect: 'error', signal: AbortSignal.timeout(15000),
    headers: { authorization: `Bearer ${token}` }
  });
  if (!response.ok) throw new Error(`Bliss receipt returned HTTP ${response.status}${await refusalDetail(response)}`);
  const { receipt, executionAuthorized, providerCall } = await response.json();
  if (executionAuthorized !== false || providerCall !== false || receipt?.id !== permit
      || receipt.topic !== packet.topic || receipt.evidenceSha256 !== packet.evidenceSha256
      || receipt.status !== 'ANSWERED' || !receipt.providerResponseId || !receipt.advice)
    throw new Error('No matching answered receipt; do not retry generation automatically');
  return receipt;
}

// Separate from the existing Factory offline-only OIDC audience. The hosted
// Bliss verifier must explicitly accept this purpose before live invocation.
export const engineeringAudience = 'alpha-aiag://bliss/gemini-engineering/v1';

export async function engineeringWorkloadToken(env = process.env, fetcher = fetch) {
  const requestToken = env.ACTIONS_ID_TOKEN_REQUEST_TOKEN;
  if (!requestToken || !env.ACTIONS_ID_TOKEN_REQUEST_URL) throw new Error('GitHub workload identity unavailable');
  const url = new URL(env.ACTIONS_ID_TOKEN_REQUEST_URL);
  const host = url.hostname;
  const allowed = host === 'pipelines.actions.githubusercontent.com'
    || /^run-actions-[1-9][0-9]{0,2}-azure-[a-z][a-z0-9-]{2,24}\.actions\.githubusercontent\.com$/.test(host)
    || /^pipelinesghub[a-z]{3,8}[0-9]{1,3}\.actions\.githubusercontent\.com$/.test(host);
  if (url.protocol !== 'https:' || !allowed || url.username || url.password || url.port || url.hash)
    throw new Error('GitHub workload identity origin not allowed');
  url.searchParams.set('audience', engineeringAudience);
  const response = await fetcher(url, { redirect: 'error', signal: AbortSignal.timeout(10000),
    headers: { authorization: 'Bearer ' + requestToken, accept: 'application/json' } });
  if (!response.ok) throw new Error('GitHub workload identity unavailable');
  const token = (await response.json())?.value;
  if (typeof token !== 'string' || token.length > 20000 || !/^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/.test(token))
    throw new Error('Invalid GitHub workload identity response');
  // Format check only; the hosted Bliss boundary must verify the signature and claims.
  return token;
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

// A bounded reference to an existing Factory receipt, not proof of its
// authenticity. The Factory adapter must read it from the canonical store
// and the exact packet still requires server-side authorization.
export function factoryReceiptReference(value) {
  const fields = ['mission_id', 'job_id', 'run_id', 'receipt_id', 'evidence_sha256'];
  if (!value || typeof value !== 'object' || Array.isArray(value)
      || Object.keys(value).length !== fields.length
      || fields.some(key => typeof value[key] !== 'string')
      || !/^[A-Za-z0-9_-]{8,120}$/.test(value.mission_id)
      || ['job_id', 'run_id', 'receipt_id'].some(key => !uuid.test(value[key]) || value[key] === '00000000-0000-0000-0000-000000000000')
      || !/^[0-9a-f]{64}$/.test(value.evidence_sha256))
    throw new Error('Invalid Factory receipt reference');
  return Object.fromEntries(fields.map(key => [key, value[key]]));
}

export const DISPOSITIONS = ['PASSED', 'FAILED', 'NEUTRAL', 'PENDING', 'INTENTIONAL_EVENT_GATE', 'SKIPPED_UNEXPLAINED', 'EXTERNAL_CHECK'];
export const DISPOSITION_LEGEND = 'INTENTIONAL_EVENT_GATE: the workflow file of the executed revision requires workflow_dispatch '
  + '(directly or through skipped needs) and the run event differs, so the skip is by design, not a defect. '
  + 'SKIPPED_UNEXPLAINED: skipped without that proof. EXECUTED_SOURCE_UNVERIFIED: only push runs are proven to execute '
  + 'the head_sha workflow file; pull_request, pull_request_target and any other or unknown event are not, and '
  + 'headFileEventGate describes only the reviewed head file and is not proof. '
  + 'EXTERNAL_CHECK: not a GitHub Actions job. conclusion is the raw GitHub value.';
// Positive proof only: a push run executes the workflow file of its head_sha commit. Every other event is
// unverified unless explicitly added here after review - pull_request runs execute the unrecorded
// refs/pull/N/merge revision, pull_request_target runs execute the base branch, and unknown or future
// events are never assumed to be safe. workflow_dispatch keeps its existing path: it can never prove a
// dispatch gate, so it ends in NO_EVENT_GATE (or JOB_NOT_RESOLVED) either way.
const SOURCE_PROVEN_EVENTS = Object.freeze(['push']);
const FAILED = ['failure', 'timed_out', 'cancelled', 'action_required', 'startup_failure', 'stale'];
const DISPATCH_GATE = /^github\.event_name\s*==\s*'workflow_dispatch'\s*&&/;
const NEEDS_ESCAPE = /\b(?:always|failure|cancelled)\s*\(/;

// Top-level `||` (outside parentheses) would make the workflow_dispatch conjunct optional.
function topLevelOr(text) {
  let depth = 0;
  for (let i = 0; i < text.length - 1; i++) {
    const c = text[i];
    if (c === '(') depth++;
    else if (c === ')') depth--;
    else if (depth === 0 && c === '|' && text[i + 1] === '|') return true;
  }
  return false;
}

// Minimal reader for the workflow file's top-level jobs: key, optional name, `if` and `needs`.
// Anything it cannot read exactly yields no job, which classifies as SKIPPED_UNEXPLAINED.
export function workflowJobs(source) {
  const lines = String(source).split(/\r?\n/);
  const start = lines.findIndex(line => /^jobs:\s*$/.test(line));
  if (start < 0) return null;
  const jobs = new Map();
  let job = null, field = null;
  for (const line of lines.slice(start + 1)) {
    if (/^\S/.test(line)) break;
    const key = /^  ([A-Za-z0-9_-]+):\s*$/.exec(line);
    if (key) { job = { key: key[1], name: key[1], if: null, needs: [] }; jobs.set(job.key, job); field = null; continue; }
    if (!job) continue;
    const prop = /^    ([A-Za-z-]+):\s*(.*)$/.exec(line);
    if (prop) {
      field = null;
      const [, name, rawValue] = prop, value = rawValue.trim();
      if (name === 'name') job.name = value.replace(/^['"]|['"]$/g, '');
      else if (name === 'needs') job.needs = value.replace(/^\[|\]$/g, '').split(',').map(x => x.trim()).filter(Boolean);
      else if (name === 'if') {
        if (/^[>|]-?$/.test(value)) { job.if = ''; field = 'if'; }
        else job.if = value.replace(/^\$\{\{\s*|\s*\}\}$/g, '');
      }
      continue;
    }
    if (field === 'if' && /^      \S/.test(line)) job.if = (job.if + ' ' + line.trim()).trim();
    else if (!/^\s*$/.test(line) && !/^      /.test(line)) field = null;
  }
  return jobs;
}

function dispatchGated(job, jobs, seen = new Set()) {
  if (!job || seen.has(job.key)) return false;
  seen.add(job.key);
  const condition = (job.if ?? '').replace(/^\$\{\{\s*|\s*\}\}$/g, '').trim();
  if (DISPATCH_GATE.test(condition) && !topLevelOr(condition)) return true;
  // A job skipped only because every job it needs was dispatch-gated is gated too,
  // unless its condition can run after skipped needs.
  return job.needs.length > 0 && !NEEDS_ESCAPE.test(condition)
    && job.needs.every(need => dispatchGated(jobs.get(need), jobs, seen));
}

// Reads at most one workflow run per check suite and one workflow file per path, cached.
export function checkContextReader(repository, headSha, readGitHub) {
  const suites = new Map(), sources = new Map();
  const read = (cache, key, load) => {
    if (!cache.has(key)) { try { cache.set(key, load()); } catch { cache.set(key, null); } }
    return cache.get(key);
  };
  return run => {
    if (run.status !== 'completed') return { disposition: 'PENDING' };
    if (run.conclusion === 'success') return { disposition: 'PASSED' };
    if (FAILED.includes(run.conclusion)) return { disposition: 'FAILED' };
    if (run.conclusion === 'neutral') return { disposition: 'NEUTRAL' };
    if (run.app?.slug !== undefined && run.app.slug !== 'github-actions') return { disposition: 'EXTERNAL_CHECK' };
    if (run.conclusion !== 'skipped') return { disposition: 'SKIPPED_UNEXPLAINED', reason: 'UNRECOGNIZED_CONCLUSION' };
    const suite = run.check_suite?.id;
    if (!Number.isSafeInteger(suite) || suite <= 0) return { disposition: 'SKIPPED_UNEXPLAINED', reason: 'NO_CHECK_SUITE' };
    const workflowRun = read(suites, suite, () => {
      const runs = readGitHub(`repos/${repository}/actions/runs?check_suite_id=${suite}&per_page=2`)?.workflow_runs;
      return Array.isArray(runs) && runs.length === 1 ? runs[0] : null;
    });
    if (!workflowRun || workflowRun.head_sha !== headSha || typeof workflowRun.event !== 'string'
        || !/^\.github\/workflows\/[\w.-]{1,80}\.ya?ml$/.test(workflowRun.path ?? ''))
      return { disposition: 'SKIPPED_UNEXPLAINED', reason: 'WORKFLOW_RUN_UNVERIFIED' };
    const base = { event: workflowRun.event.slice(0, 40), workflow: workflowRun.path };
    // Only a run whose executed revision is its head_sha (already equal to the reviewed head) can prove a gate.
    const executedAtHead = SOURCE_PROVEN_EVENTS.includes(workflowRun.event) || workflowRun.event === 'workflow_dispatch';
    const jobs = read(sources, workflowRun.path, () => {
      const file = readGitHub(`repos/${repository}/contents/${workflowRun.path}?ref=${headSha}`);
      if (file?.encoding !== 'base64' || typeof file.content !== 'string') return null;
      return workflowJobs(Buffer.from(file.content, 'base64').toString('utf8'));
    });
    const matches = jobs ? [...jobs.values()].filter(job => job.name === run.name || (job.name === job.key && job.key === run.name)) : [];
    if (!executedAtHead)
      return { ...base, disposition: 'SKIPPED_UNEXPLAINED', reason: 'EXECUTED_SOURCE_UNVERIFIED',
        headFileEventGate: matches.length === 1 && dispatchGated(matches[0], jobs) };
    if (matches.length !== 1) return { ...base, disposition: 'SKIPPED_UNEXPLAINED', reason: 'JOB_NOT_RESOLVED' };
    if (workflowRun.event !== 'workflow_dispatch' && dispatchGated(matches[0], jobs))
      return { ...base, disposition: 'INTENTIONAL_EVENT_GATE' };
    return { ...base, disposition: 'SKIPPED_UNEXPLAINED', reason: 'NO_EVENT_GATE' };
  };
}

export function buildPacket([phase, correlationId, repository, number, ...extra], readGitHub = github) {
  const pull = pullEvidence(repository, number, readGitHub);
  if (phase === 'recommend' && extra.length === 0) {
    const { check_runs: runs, total_count: total } = readGitHub(`repos/${repository}/commits/${pull.headSha}/check-runs?per_page=100`);
    if (!Array.isArray(runs) || runs.some(run => run.head_sha !== pull.headSha))
      throw new Error('Invalid initial CI provenance');
    // Bounded metadata only: no logs, diffs, credentials or untrusted free-form text.
    // Raw name/id/status/conclusion are kept unchanged; `disposition` adds source-grounded context so a
    // reviewer can tell an intentionally event-gated job from an unexplained skip or a real failure.
    const context = checkContextReader(repository, pull.headSha, readGitHub);
    const checks = runs.slice(0, 12).map(run => ({ name: String(run.name).slice(0, 100), id: run.id,
      status: run.status ?? null, conclusion: run.conclusion ?? null, ...context(run) }));
    return snapshot(recommendation, correlationId, { pull, checks,
      checkCount: total ?? runs.length, checksTruncated: (total ?? runs.length) > checks.length,
      dispositionLegend: DISPOSITION_LEGEND });
  }
  const withFactory = phase === 'review-factory';
  if ((!withFactory && phase !== 'review') || extra.length < (withFactory ? 3 : 2))
    throw new Error('Review requires a recommendation receipt and required check names');
  const [priorPath, ...rest] = extra;
  const factoryReceipt = withFactory
    ? factoryReceiptReference(JSON.parse(readFileSync(rest[0], 'utf8'))) : null;
  const required = withFactory ? rest.slice(1) : rest;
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
  return snapshot(resultReview, correlationId, { pull, checks,
    ...(factoryReceipt ? { factoryReceipt } : {}), recommendation: {
    receiptId: receipt.id, providerResponseId: receipt.providerResponseId,
    originalHeadSha: original.pull.headSha, originalObservedAt: original.observedAt ?? null,
    evidenceSha256: receipt.evidenceSha256, advice: receipt.advice
  } });
}

// Reserve the private output before invoking any producer. A failed or
// interrupted dispatch leaves the file in place; use a distinct recovery
// output with read-workload-file, never repeat a generation automatically.
export async function saveHandoff(path, produce) {
  const fd = openSync(path, 'wx', 0o600);
  try {
    const result = await produce();
    writeFileSync(fd, JSON.stringify(result, null, 2) + '\n', 'utf8');
    fsyncSync(fd);
    return result;
  } finally {
    closeSync(fd);
  }
}

async function main([command, ...args]) {
  if (command === 'snapshot-file' && args.length >= 5) {
    const [output, ...snapshotArgs] = args;
    const packet = await saveHandoff(output, () => buildPacket(snapshotArgs));
    return { topic: packet.topic, evidenceSha256: packet.evidenceSha256, saved: true };
  }
  if (['advise-workload-file', 'read-workload-file'].includes(command) && args.length === 3) {
    const [packetPath, permit, output] = args;
    const packet = JSON.parse(readFileSync(packetPath, 'utf8'));
    if (process.env.BLISS_GITHUB_ENGINEERING_AUTH_ENABLED !== 'YES')
      throw new Error('Hosted engineering workload authentication is not enabled');
    const operation = command === 'read-workload-file' ? readEngineeringReceipt : advise;
    const { receipt } = await saveHandoff(output, async () => {
      const token = await engineeringWorkloadToken();
      return { packet, receipt: await operation(process.env.BLISS_ORIGIN, token, permit, packet) };
    });
    // The full packet and response stay in the private handoff file, not stdout.
    return { permit: receipt.id, topic: receipt.topic, evidenceSha256: receipt.evidenceSha256,
      status: receipt.status, saved: true };
  }
  if (command === 'snapshot') return buildPacket(args);
  // Explicit machine mode; do not fall back to exporting a human session.
  if (['advise-workload', 'read-workload'].includes(command) && args.length === 2) {
    const [packetPath, permit] = args;
    const packet = JSON.parse(readFileSync(packetPath, 'utf8'));
    if (process.env.BLISS_GITHUB_ENGINEERING_AUTH_ENABLED !== 'YES')
      throw new Error('Hosted engineering workload authentication is not enabled');
    const token = await engineeringWorkloadToken();
    const operation = command === 'read-workload' ? readEngineeringReceipt : advise;
    return { packet, receipt: await operation(process.env.BLISS_ORIGIN, token, permit, packet) };
  }
  if (command === 'advise' && args.length === 2) {
    const [packetPath, permit] = args;
    const packet = JSON.parse(readFileSync(packetPath, 'utf8'));
    return { packet, receipt: await advise(process.env.BLISS_ORIGIN, process.env.BLISS_STAFF_TOKEN, permit, packet) };
  }
  throw new Error('Use snapshot-file <output> recommend|review|review-factory or advise-workload-file|read-workload-file <packet> <permit> <output>');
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
