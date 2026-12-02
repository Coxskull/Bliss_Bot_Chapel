-- Review SQL only: apply via a generated migration after isolated acceptance
-- and owner approval of the separate image project budget. Not auto-applied.
begin;
create table public.alpha_ask_illustration_receipts (
 receipt_id uuid primary key default gen_random_uuid(),
 request_key uuid unique not null,
 session_hash text not null check(session_hash ~ '^[0-9a-f]{64}$'),
 ip_hash text not null check(ip_hash ~ '^[0-9a-f]{64}$'),
 input_hash text not null check(input_hash ~ '^[0-9a-f]{64}$'),
 state text not null default 'RESERVED' check(state in ('RESERVED','SETTLED','UNKNOWN')),
 reserved_usd numeric(12,8) not null default .10 check(reserved_usd=.10),
 actual_usd numeric(12,8) check(actual_usd between 0 and .10),
 provider_id text,output_hash text,input_tokens integer,output_tokens integer,
 created_at timestamptz not null default now(),settled_at timestamptz,
 notice_version text not null default 'AGM-ASK-ALPHA-ILLUSTRATION-2026-12-02',
 model text not null default 'gpt-image-2.5-flare'
);
alter table public.alpha_ask_illustration_receipts enable row level security;
revoke all on public.alpha_ask_illustration_receipts from public,anon,authenticated,service_role;
grant select,insert,update on public.alpha_ask_illustration_receipts to service_role;
create function public.alpha_ask_illustration_reserve(p_request_key uuid,p_session_hash text,p_ip_hash text,p_input_hash text)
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
 -- Proposed pilot caps, not an authorization: $0.20 UTC day, $1 lifetime.
 if (select coalesce(sum(r.reserved_usd),0) from public.alpha_ask_illustration_receipts r where r.created_at >= date_trunc('day',now(),'UTC'))+.10>.20
 or (select coalesce(sum(r.reserved_usd),0) from public.alpha_ask_illustration_receipts r)+.10>1.00
 or exists(select 1 from public.alpha_ask_illustration_receipts r where r.created_at>=date_trunc('day',now(),'UTC') and (r.session_hash=p_session_hash or r.ip_hash=p_ip_hash))
 then raise exception 'IMAGE_PILOT_LIMIT';end if;
 return query insert into public.alpha_ask_illustration_receipts as r(request_key,session_hash,ip_hash,input_hash)
 values(p_request_key,p_session_hash,p_ip_hash,p_input_hash) returning r.receipt_id,r.state,false;
end; $$;
create function public.alpha_ask_illustration_settle(p_receipt_id uuid,p_state text,p_actual_usd numeric,p_provider_id text,p_output_hash text,p_input_tokens integer,p_output_tokens integer)
returns boolean language plpgsql security invoker set search_path='' as $$
begin
 if p_state not in ('SETTLED','UNKNOWN') then return false;end if;
 if p_state='SETTLED' and (p_actual_usd is null or p_actual_usd<0 or p_actual_usd>.10 or p_provider_id is null or length(p_provider_id) not between 1 and 180 or p_output_hash is null or p_output_hash !~ '^[0-9a-f]{64}$' or p_input_tokens is null or p_input_tokens<0 or p_output_tokens is null or p_output_tokens<=0) then return false;end if;
 update public.alpha_ask_illustration_receipts set state=p_state,actual_usd=case when p_state='SETTLED' then p_actual_usd end,provider_id=p_provider_id,output_hash=p_output_hash,input_tokens=p_input_tokens,output_tokens=p_output_tokens,settled_at=now()
 where receipt_id=p_receipt_id and state='RESERVED';
 return found;
end;$$;
revoke all on function public.alpha_ask_illustration_reserve(uuid,text,text,text) from public,anon,authenticated,service_role;
revoke all on function public.alpha_ask_illustration_settle(uuid,text,numeric,text,text,integer,integer) from public,anon,authenticated,service_role;
grant execute on function public.alpha_ask_illustration_reserve(uuid,text,text,text), public.alpha_ask_illustration_settle(uuid,text,numeric,text,text,integer,integer) to service_role;
commit;
