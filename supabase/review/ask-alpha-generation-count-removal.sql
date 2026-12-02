-- Owner requests removal of fixed per-visitor generation count.
-- Dollar ceilings, global serialization, unresolved holds, idempotency and
-- authentication-repair ceiling remain. No increase to existing authorized spend.
begin;
create or replace function public.alpha_ask_illustration_reserve(p_request_key uuid,p_session_hash text,p_ip_hash text,p_input_hash text)
returns table(receipt_id uuid,state text,is_replay boolean)
language plpgsql security invoker set search_path='' as $$
declare old_row public.alpha_ask_illustration_receipts%rowtype;
begin
 perform pg_catalog.pg_advisory_xact_lock(84109271);
 select * into old_row from public.alpha_ask_illustration_receipts r where r.request_key=p_request_key;
 if found then
  if old_row.session_hash<>p_session_hash or old_row.ip_hash<>p_ip_hash or old_row.input_hash<>p_input_hash then raise exception 'REQUEST_MISMATCH'; end if;
  return query select old_row.receipt_id,old_row.state,true;return;
 end if;
 -- Stop new calls on an unresolved receipt, including abandoned reservations.
 if exists(select 1 from public.alpha_ask_illustration_receipts r where r.state in ('RESERVED','UNKNOWN')) then raise exception 'UNRECONCILED_IMAGE_USAGE';end if;
 if (select count(*) from public.alpha_ask_illustration_receipts r where r.created_at>=date_trunc('day',now(),'UTC') and r.state='AUTH_REJECTED')>=2
 then raise exception 'IMAGE_AUTH_REPAIR_REQUIRED';end if;
 -- Enforce dollar ceilings, not a fixed daily count per visitor. Successful
 -- receipts use verified actual cost; unresolved and reviewed failures retain
 -- full conservative lifetime exposure. Auth-rejected calls retain lifetime
 -- exposure and an independent rejection ceiling. Never auto-retry.
 if (select coalesce(sum(case when r.state='SETTLED' then greatest(coalesce(r.actual_usd,r.reserved_usd),0)
 when r.state='FAILED_REVIEWED' and r.actual_usd=0 then 0 else r.reserved_usd end),0)
 from public.alpha_ask_illustration_receipts r where r.created_at >= date_trunc('day',now(),'UTC') and r.state <> 'AUTH_REJECTED')+.10>.20
 or (select coalesce(sum(case when r.state='SETTLED' then greatest(coalesce(r.actual_usd,r.reserved_usd),0) else r.reserved_usd end),0) from public.alpha_ask_illustration_receipts r)+.10>1.00
 then raise exception 'IMAGE_PILOT_LIMIT';end if;
 return query insert into public.alpha_ask_illustration_receipts as r(request_key,session_hash,ip_hash,input_hash)
 values(p_request_key,p_session_hash,p_ip_hash,p_input_hash) returning r.receipt_id,r.state,false;
end; $$;
commit;
