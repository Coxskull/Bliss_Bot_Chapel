-- Ask Alpha text-chat hardening: truthful in-flight counts and in-flight backpressure.
-- In-flight limits bound simultaneous requests only; they are not daily or
-- per-visitor quotas. No provider budget, image control or settle change.
begin;

create or replace function public.alpha_ask_alpha_reserve(
 p_request_key uuid,p_session_hash text,p_ip_hash text,p_input_hash text,
 p_audience text,p_notice_version text,p_marketing_opt_in boolean)
returns table(receipt_id uuid,state text,is_replay boolean)
language plpgsql security definer set search_path='' as $$
declare old_row public.alpha_ask_alpha_turns%rowtype;
begin
 if p_request_key is null or p_session_hash is null or p_session_hash !~ '^[a-f0-9]{64}$'
 or p_ip_hash is null or p_ip_hash !~ '^[a-f0-9]{64}$'
 or p_input_hash is null or p_input_hash !~ '^[a-f0-9]{64}$'
 or p_audience is null or p_audience not in ('advertiser','creator','support','general')
 or p_notice_version is distinct from 'AGM-ASK-ALPHA-AI-2026-11-08'
 or p_marketing_opt_in is null
 then raise exception 'INVALID_ASK_ALPHA_REQUEST' using errcode='22023';end if;

 if not pg_catalog.pg_try_advisory_xact_lock(pg_catalog.hashtextextended('ask-alpha-request:'||p_request_key::text,0))
 then raise exception 'ASK_ALPHA_REQUEST_BUSY' using errcode='P0001';end if;
 select * into old_row from public.alpha_ask_alpha_turns t where t.request_key=p_request_key;
 if found then
  if old_row.session_hash is distinct from p_session_hash or old_row.ip_hash is distinct from p_ip_hash
  or old_row.input_hash is distinct from p_input_hash or old_row.audience is distinct from p_audience
  or old_row.notice_version is distinct from p_notice_version or old_row.marketing_opt_in is distinct from p_marketing_opt_in
  then raise exception 'IDEMPOTENCY_CONFLICT' using errcode='23505';end if;
  return query select old_row.id,old_row.state,true;return;
 end if;
 if not exists(select 1 from public.alpha_ask_alpha_settings s where s.id=1 and s.enabled=true)
 then raise exception 'ASK_ALPHA_DISABLED' using errcode='P0001';end if;
 if not pg_catalog.pg_try_advisory_xact_lock(2942,pg_catalog.hashtext(p_session_hash))
 then raise exception 'ASK_ALPHA_SESSION_BUSY' using errcode='P0001';end if;

 -- Any session's dispatch older than two minutes (provider/body deadline 15s)
 -- is abandoned: keep its full reservation as UNKNOWN. SKIP LOCKED avoids
 -- waiting on, or deadlocking with, a concurrent settle or sweep.
 update public.alpha_ask_alpha_turns t set state='UNKNOWN',finished_at=pg_catalog.now()
 where t.id in (select s.id from public.alpha_ask_alpha_turns s
  where s.state='RESERVED' and s.created_at<pg_catalog.now()-interval '2 minutes'
  for update skip locked);
 if exists(select 1 from public.alpha_ask_alpha_turns t where t.session_hash=p_session_hash and t.state='RESERVED')
 then raise exception 'ASK_ALPHA_SESSION_BUSY' using errcode='P0001';end if;

 -- Client-generated session ids are unbounded, so bound simultaneous
 -- dispatches per network identity (3) and overall (50 soft breaker).
 perform pg_catalog.pg_advisory_xact_lock(2943,pg_catalog.hashtext(p_ip_hash));
 if (select count(*) from public.alpha_ask_alpha_turns t where t.state='RESERVED' and t.ip_hash=p_ip_hash)>=3
 then raise exception 'ASK_ALPHA_IP_BUSY' using errcode='P0001';end if;
 if (select count(*) from public.alpha_ask_alpha_turns t where t.state='RESERVED')>=50
 then raise exception 'ASK_ALPHA_CAPACITY_BUSY' using errcode='P0001';end if;

 insert into public.alpha_ask_alpha_turns(request_key,session_hash,ip_hash,input_hash,audience,notice_version,marketing_opt_in)
 values(p_request_key,p_session_hash,p_ip_hash,p_input_hash,p_audience,p_notice_version,p_marketing_opt_in)
 returning id into receipt_id;
 state:='RESERVED';is_replay:=false;return next;
end;$$;
revoke all on function public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean) from public,anon,authenticated,service_role;
grant execute on function public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean) to service_role;

create or replace view public.alpha_ask_alpha_usage_status with (security_barrier=true) as
select s.enabled,s.metered_month,s.externally_billed_usd,s.verified_at,
 (s.metered_month is not distinct from (pg_catalog.date_trunc('month',pg_catalog.now(),'UTC') at time zone 'UTC')::date
 and s.verified_at is not null and s.verified_at<=pg_catalog.now()
 and s.verified_at>=pg_catalog.now()-interval '24 hours') as external_evidence_current,
 (select count(*) from public.alpha_ask_alpha_turns t where t.state='UNKNOWN') as unknown_receipts,
 (select count(*) from public.alpha_ask_alpha_turns t where t.state='RESERVED') as in_flight_receipts,
 (select coalesce(sum(case when t.state='SETTLED' then t.actual_usd
 else greatest(t.reserved_usd,coalesce(t.actual_usd,0)) end),0)
 from public.alpha_ask_alpha_turns t where t.created_at>=pg_catalog.date_trunc('day',pg_catalog.now(),'UTC')) as day_conservative_usd,
 (select coalesce(sum(case when t.state='SETTLED' then t.actual_usd
 else greatest(t.reserved_usd,coalesce(t.actual_usd,0)) end),0)
 from public.alpha_ask_alpha_turns t where t.created_at>=pg_catalog.date_trunc('month',pg_catalog.now(),'UTC')) as month_conservative_usd,
 (select count(*) from public.alpha_ask_alpha_turns t where t.state='RESERVED'
 and t.created_at<pg_catalog.now()-interval '2 minutes') as stale_in_flight_receipts
from public.alpha_ask_alpha_settings s where s.id=1;
revoke all on public.alpha_ask_alpha_usage_status from public,anon,authenticated,service_role;
grant select on public.alpha_ask_alpha_usage_status to service_role;

commit;
