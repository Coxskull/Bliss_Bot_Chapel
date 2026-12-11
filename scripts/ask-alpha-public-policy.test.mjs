import assert from "node:assert/strict";
import { execFileSync, execFile } from "node:child_process";
import { randomUUID, randomBytes, createHash } from "node:crypto";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";

if (process.env.ALPHA_ASK_ALPHA_LOCAL_FIXTURE !== "true" || process.env.PGHOST !== "127.0.0.1"
  || !/^ask_alpha_fixture(?:_[a-z0-9]+)*$/.test(process.env.PGDATABASE ?? ""))
  throw Error("Explicit disposable localhost fixture configuration required");
const env = { ...process.env, PGDATABASE: "postgres", PGUSER: "postgres", PGOPTIONS: "" };
for (const key of ["PGHOSTADDR", "PGSERVICE", "PGSERVICEFILE"]) delete env[key];
const database = "ask_alpha_fixture_" + randomBytes(6).toString("hex");
const args = ["-X", "-qAt", "-v", "ON_ERROR_STOP=1"];
execFileSync("psql", [...args, "-c", `CREATE DATABASE ${database}`], { env, encoding: "utf8", timeout: 10000 });
env.PGDATABASE = database;
const sql = statement => execFileSync("psql", [...args, "-c", statement], { env, encoding: "utf8", timeout: 15000 }).trim();
const apply = (path, vars = {}) => execFileSync("psql", [...args,
  ...Object.entries(vars).flatMap(([key, value]) => ["-v", `${key}=${value}`]),
  "-f", fileURLToPath(new URL("../" + path, import.meta.url))], { env, encoding: "utf8", timeout: 15000 });
const run = promisify(execFile);
const hash = value => createHash("sha256").update(value).digest("hex");
const ip = "b".repeat(64), input = "c".repeat(64), session = "a".repeat(64);
const rpc = (key = randomUUID(), sh = session, ih = input, network = ip) =>
  `public.alpha_ask_alpha_reserve('${key}','${sh}','${network}','${ih}','general','AGM-ASK-ALPHA-AI-2026-11-08',false)`;
const reserve = (...params) => JSON.parse(sql(`set role service_role;select row_to_json(r) from ${rpc(...params)} r`));
const deny = (statement, marker) => {
  assert.throws(() => sql(statement), error => String(error.stderr).includes(marker));
};
const settle = receipt => assert.equal(sql(`set role service_role;select public.alpha_ask_alpha_settle(
 '${receipt}','SETTLED','resp_fixture','${input}',100,120,.00007)`), "t");
let checks = 0;
const pass = message => { checks++; console.log(`PASS ${message}`); };
sql(`do $$begin
 if not exists(select 1 from pg_roles where rolname='anon') then create role anon nologin;end if;
 if not exists(select 1 from pg_roles where rolname='authenticated') then create role authenticated nologin;end if;
 if not exists(select 1 from pg_roles where rolname='service_role') then create role service_role nologin bypassrls;end if;
end$$;`);
apply("scripts/ask-alpha-public-policy-fixture.sql");
deny(`set role service_role;select * from ${rpc()}`, "ASK_ALPHA_METERING_NOT_VERIFIED");
pass("legacy stale-meter blocker reproduced");
sql("update public.alpha_ask_alpha_settings set metered_month=(date_trunc('month',now(),'UTC') at time zone 'UTC')::date,verified_at=now(),externally_billed_usd=0");
for (const count of [6, 12, 100]) {
  sql(`truncate public.alpha_ask_alpha_turns;
   insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version,state,actual_usd,input_tokens,output_tokens,provider_request_id,output_hash)
   select gen_random_uuid(),${count === 100 ? "md5(i::text)||md5(i::text)" : "'" + session + "'"},
    ${count === 6 ? "'" + ip + "'" : "md5(i::text)||md5(i::text)"},'${input}',
    'general','AGM-ASK-ALPHA-AI-2026-11-08','SETTLED',0,0,0,'resp_fixture','${input}' from generate_series(1,${count}) i`);
  deny(`set role service_role;select * from ${rpc()}`, "ASK_ALPHA_RATE_LIMITED");
}
pass("legacy fixed quotas reproduced");
sql("truncate public.alpha_ask_alpha_turns;update public.alpha_ask_alpha_settings set metered_month=null,verified_at=null,externally_billed_usd=50");
const settings = sql("select row_to_json(s) from public.alpha_ask_alpha_settings s");
const definitions = () => sql(`select json_agg(json_build_object('name',p.proname,'definition',pg_get_functiondef(p.oid)) order by p.proname)
 from pg_proc p join pg_namespace n on n.oid=p.pronamespace where n.nspname='public'
 and (p.proname like 'alpha_ask_illustration_%' or p.proname like 'alpha_ask_batch_%'
 or p.proname in ('alpha_ask_alpha_shared_project_guard','alpha_ask_alpha_settle'))`);
const unchangedFunctions = definitions();
const migration = "supabase/migrations/20261211012000_alpha_ask_alpha_public_policy.sql";
const hardening = "supabase/migrations/20261211020000_alpha_ask_alpha_inflight_hardening.sql";
apply(migration);
apply(hardening);
assert.equal(sql("select row_to_json(s) from public.alpha_ask_alpha_settings s"), settings);
assert.equal(definitions(), unchangedFunctions);
pass("migration preserves finance evidence, image functions, shared guard and settle RPC");
sql(`begin;update public.alpha_ask_alpha_settings set metered_month=(date_trunc('month',now(),'UTC') at time zone 'UTC')::date-interval '1 month',
 verified_at=now()-interval '10 days';set local role service_role;
 select * from ${rpc(randomUUID(), hash("stale-nonnull"))};rollback;`);
deny(`begin;delete from public.alpha_ask_alpha_settings;set local role service_role;select * from ${rpc()}`, "ASK_ALPHA_DISABLED");
assert.equal(sql("select row_to_json(s) from public.alpha_ask_alpha_settings s"), settings);
pass("stale nonnull evidence does not block chat; absent settings still fail closed");
const unknown = randomUUID();
sql(`insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version,state,actual_usd,input_tokens,output_tokens,provider_request_id,output_hash)
 values(gen_random_uuid(),'${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','SETTLED',20,1,1,'resp_known','${input}');
 insert into public.alpha_ask_alpha_turns(id,request_key,session_hash,ip_hash,input_hash,audience,notice_version,state)
 values('${unknown}',gen_random_uuid(),'${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','UNKNOWN')`);
for (let i = 0; i < 101; i++) settle(reserve().receipt_id);
const usage = JSON.parse(sql("set role service_role;select row_to_json(s) from public.alpha_ask_alpha_usage_status s"));
assert.equal(Number(usage.day_conservative_usd), 20.01707);
assert.equal(Number(usage.month_conservative_usd), 20.01707);
assert.equal(Number(usage.unknown_receipts), 1);
assert.equal(usage.external_evidence_current, false);
assert.equal(Number(usage.externally_billed_usd), 50);
pass("101 same-IP/session turns exceed all old quotas and dollar caps despite missing/stale evidence and UNKNOWN charge");

const concurrent = await Promise.all(Array.from({ length: 8 }, (_, i) =>
  run("psql", [...args, "-c", `set role service_role;select row_to_json(r) from ${rpc(randomUUID(), hash("concurrent" + i), input, hash("network" + i))} r`], { env, timeout: 15000 })));
assert.ok(concurrent.every(r => JSON.parse(r.stdout).state === "RESERVED"));
pass("eight simultaneous independent sessions exceed the old global five-reservation ceiling");
const sameSession = hash("same-session"), sameKey = randomUUID();
const races = await Promise.allSettled(Array.from({ length: 4 }, () => run("psql", [...args, "-c",
  `begin;set local role service_role;select row_to_json(r) from ${rpc(randomUUID(), sameSession)} r;select pg_sleep(.1);commit;`], { env, timeout: 15000 })));
assert.equal(races.filter(r => r.status === "fulfilled").length, 1);
assert.equal(Number(sql(`select count(*) from public.alpha_ask_alpha_turns where session_hash='${sameSession}' and state='RESERVED'`)), 1);
assert.ok(races.filter(r => r.status === "rejected").every(r => r.reason.stderr.includes("ASK_ALPHA_SESSION_BUSY")));
const first = reserve(sameKey, hash("idempotency"));
assert.equal(reserve(sameKey, hash("idempotency")).is_replay, true);
deny(`set role service_role;select * from ${rpc(sameKey, hash("idempotency"), hash("different"))}`, "IDEMPOTENCY_CONFLICT");
assert.equal(Number(sql(`select count(*) from public.alpha_ask_alpha_turns where request_key='${sameKey}'`)), 1);
settle(first.receipt_id);
pass("single in-flight session and immutable request-key deduplication survive concurrency");

const abandonedSession = hash("abandoned"), abandoned = reserve(randomUUID(), abandonedSession);
sql(`update public.alpha_ask_alpha_turns set created_at=now()-interval '3 minutes' where id='${abandoned.receipt_id}'`);
const replacement = reserve(randomUUID(), abandonedSession);
assert.equal(sql(`select state from public.alpha_ask_alpha_turns where id='${abandoned.receipt_id}'`), "UNKNOWN");
assert.equal(Number(sql(`select reserved_usd from public.alpha_ask_alpha_turns where id='${abandoned.receipt_id}'`)), .01);
settle(replacement.receipt_id);
pass("abandoned dispatch is retained as conservative UNKNOWN while the session recovers");
const idle = reserve(randomUUID(), hash("idle-session"), input);
sql(`update public.alpha_ask_alpha_turns set created_at=now()-interval '3 minutes' where id='${idle.receipt_id}'`);
assert.equal(Number(sql(`begin;insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version,created_at)
 values(gen_random_uuid(),'${hash("aged-view")}','${hash("aged-view-ip")}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08',now()-interval '5 minutes');
 set local role service_role;select stale_in_flight_receipts from public.alpha_ask_alpha_usage_status;rollback;`)), 2);
settle(reserve(randomUUID(), hash("unrelated-session"), input, hash("unrelated-ip")).receipt_id);
assert.equal(sql(`select state from public.alpha_ask_alpha_turns where id='${idle.receipt_id}'`), "UNKNOWN");
assert.equal(Number(sql("set role service_role;select stale_in_flight_receipts from public.alpha_ask_alpha_usage_status")), 0);
pass("any session's abandoned dispatch is swept to UNKNOWN and stale in-flight work is reported");
const shared = hash("shared-network"), held = [1, 2, 3].map(i => reserve(randomUUID(), hash("shared" + i), input, shared));
deny(`set role service_role;select * from ${rpc(randomUUID(), hash("shared4"), input, shared)}`, "ASK_ALPHA_IP_BUSY");
const other = reserve(randomUUID(), hash("other-network"), input, hash("other-network"));
for (const r of [...held, other]) settle(r.receipt_id);
settle(reserve(randomUUID(), hash("shared4"), input, shared).receipt_id);
pass("per-network in-flight backpressure allows three simultaneous requests and recovers when they settle");
deny(`begin;update public.alpha_ask_alpha_turns set state='SETTLED',actual_usd=0,input_tokens=0,output_tokens=0,provider_request_id='resp_fixture',output_hash='${input}' where state='RESERVED';
 insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version)
 select gen_random_uuid(),md5('cap'||i)||md5('cap'||i),md5('capip'||i)||md5('capip'||i),'${input}','general','AGM-ASK-ALPHA-AI-2026-11-08' from generate_series(1,50) i;
 set local role service_role;select * from ${rpc(randomUUID(), hash("capacity"), input, hash("capacity-ip"))}`, "ASK_ALPHA_CAPACITY_BUSY");
assert.equal(Number(sql("select count(*) from public.alpha_ask_alpha_turns where session_hash like md5('cap1')||'%'")), 0);
pass("global in-flight breaker returns capacity backpressure at 50 simultaneous dispatches");
sql("update public.alpha_ask_alpha_settings set enabled=false");
deny(`set role service_role;select * from ${rpc()}`, "ASK_ALPHA_DISABLED");
sql("update public.alpha_ask_alpha_settings set enabled=true");
deny(`set role service_role;select * from public.alpha_ask_alpha_reserve(gen_random_uuid(),null,'${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08',false)`, "INVALID_ASK_ALPHA_REQUEST");
deny(`set role service_role;select * from public.alpha_ask_alpha_reserve(gen_random_uuid(),'${session}','${ip}','${input}','general','WRONG_NOTICE',false)`, "INVALID_ASK_ALPHA_REQUEST");
pass("emergency disable and explicit input/consent contract remain enforced");
for (const role of ["anon", "authenticated"]) {
  assert.equal(sql(`select has_function_privilege('${role}','public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean)','EXECUTE')`), "f");
  assert.equal(sql(`select has_function_privilege('${role}','public.alpha_ask_alpha_settle(uuid,text,text,text,integer,integer,numeric)','EXECUTE')`), "f");
  assert.equal(sql(`select has_table_privilege('${role}','public.alpha_ask_alpha_usage_status','SELECT')`), "f");
}
assert.equal(sql("select has_function_privilege('service_role','public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean)','EXECUTE')"), "t");
assert.equal(Number(sql("select count(*) from pg_class where relname in ('alpha_ask_alpha_turns','alpha_ask_alpha_settings') and relrowsecurity")), 2);
pass("RPC/monitoring access remains service-role-only and ledger RLS stays enabled");
const vars = { confirm: "VERIFIED_PROVIDER_RECEIPT", receipt_id: unknown,
  provider_request_id: "resp_reviewed", output_hash: input, input_tokens: "100", output_tokens: "120",
  actual_usd: "0.25", evidence_sha256: hash("independently-reviewed-fixture-evidence") };
assert.throws(() => apply("scripts/ask-alpha-reconcile-unknown.sql", { ...vars, confirm: "NO" }),
  error => String(error.stderr).includes("REVIEWED_RECEIPT_ADMIN_REQUIRED"));
assert.throws(() => apply("scripts/ask-alpha-reconcile-unknown.sql", { ...vars, actual_usd: "NaN" }),
  error => String(error.stderr).includes("INVALID_RECONCILIATION_EVIDENCE"));
apply("scripts/ask-alpha-reconcile-unknown.sql", vars);
assert.equal(sql(`select state from public.alpha_ask_alpha_turns where id='${unknown}'`), "SETTLED");
assert.equal(Number(sql(`select actual_usd from public.alpha_ask_alpha_turns where id='${unknown}'`)), .25);
assert.equal(sql(`select reconciliation_evidence_sha256 from public.alpha_ask_alpha_turns where id='${unknown}'`), vars.evidence_sha256);
assert.throws(() => apply("scripts/ask-alpha-reconcile-unknown.sql", vars), error => String(error.stderr).includes("UNKNOWN_RECEIPT_REQUIRED"));
const alerts = JSON.parse(apply("scripts/ask-alpha-public-usage-status.sql", { provider_budget_usd: "20" }).trim());
assert.equal(alerts.spend_alert, true);
assert.equal(alerts.reconciliation_alert, true);
assert.equal(alerts.evidence_alert, true);
assert.equal(alerts.stale_in_flight_alert, false);
pass("explicit reviewed reconciliation preserves real above-reservation cost and evidence, never replays");
const ledger = sql("select json_agg(row_to_json(t) order by id) from public.alpha_ask_alpha_turns t");
apply("supabase/review/ask-alpha-inflight-hardening-rollback.sql");
assert.equal(sql("select count(*) from information_schema.columns where table_name='alpha_ask_alpha_usage_status' and column_name='stale_in_flight_receipts'"), "0");
assert.equal(sql("select json_agg(row_to_json(t) order by id) from public.alpha_ask_alpha_turns t"), ledger);
pass("hardening rollback restores the public-policy reserve and view without changing the ledger");
apply("supabase/review/ask-alpha-public-policy-rollback.sql");
assert.equal(sql("select json_agg(row_to_json(t) order by id) from public.alpha_ask_alpha_turns t"), ledger);
assert.equal(sql("select row_to_json(s) from public.alpha_ask_alpha_settings s"), settings);
assert.equal(definitions(), unchangedFunctions);
deny(`set role service_role;select * from ${rpc()}`, "ASK_ALPHA_METERING_NOT_VERIFIED");
pass("rollback restores legacy availability policy without discarding ledger, evidence or image controls");
apply(migration);
apply(hardening);
settle(reserve(randomUUID(), hash("reapplied")).receipt_id);
pass("versioned migration re-applies after data-preserving rollback");
const retentionKeys = Array.from({length:4}, () => randomUUID());
const retention = JSON.parse(sql(`begin;
 insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version,state,created_at,actual_usd,input_tokens,output_tokens,provider_request_id,output_hash)
 values
 ('${retentionKeys[0]}','${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','SETTLED',now()-interval '91 days',0,0,0,'resp_retention','${input}'),
 ('${retentionKeys[1]}','${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','UNKNOWN',now()-interval '91 days',null,null,null,null,null),
 ('${retentionKeys[2]}','${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','RESERVED',now()-interval '91 days',null,null,null,null,null),
 ('${retentionKeys[3]}','${session}','${ip}','${input}','general','AGM-ASK-ALPHA-AI-2026-11-08','SETTLED',now()-interval '89 days',0,0,0,'resp_retention','${input}');
 DELETE FROM public.alpha_ask_alpha_turns
 WHERE state = 'SETTLED' AND created_at < now() - interval '90 days';
 select json_agg(request_key order by request_key) from public.alpha_ask_alpha_turns
 where request_key in (${retentionKeys.map(key => "'" + key + "'").join(",")});
 rollback;`));
assert.deepEqual(retention.sort(),retentionKeys.slice(1).sort());
pass("observed daily cleanup SQL deletes aged SETTLED only, preserving unresolved and fresh receipts");
console.log(`ASK_ALPHA_PUBLIC_POLICY_PASS checks=${checks}; provider_calls=0; database=${database}`);
