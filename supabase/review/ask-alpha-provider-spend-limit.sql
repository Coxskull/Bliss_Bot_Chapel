-- Owner confirms OpenAI's existing project spending limit is enforced.
-- Illustrations use the provider ceiling rather than additional application budgets.
-- Preserve all receipts and monetary accounting; leave text lane and other services unchanged.
begin;
alter table public.alpha_ask_illustration_receipts drop constraint alpha_ask_illustration_receipts_state_check;
alter table public.alpha_ask_illustration_receipts add constraint alpha_ask_illustration_receipts_state_check check(state in ('RESERVED','SETTLED','UNKNOWN','AUTH_REJECTED','FAILED_REVIEWED','PROVIDER_LIMIT_REJECTED'));
alter table public.alpha_ask_illustration_receipts drop constraint alpha_ask_illustration_receipts_actual_usd_check;
alter table public.alpha_ask_illustration_receipts add constraint alpha_ask_illustration_receipts_actual_usd_check check(actual_usd>=0);
drop trigger alpha_ask_illustration_shared_project_guard on public.alpha_ask_illustration_receipts;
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
 -- Provider-enforced project limit is authoritative for illustration spending.
 -- Keep idempotency, global in-flight/unknown hold and authentication guard.
 if exists(select 1 from public.alpha_ask_illustration_receipts r where r.state='PROVIDER_LIMIT_REJECTED' and r.settled_at>now()-interval '60 seconds') then raise exception 'IMAGE_PROVIDER_LIMIT_COOLDOWN';end if;
 return query insert into public.alpha_ask_illustration_receipts as r(request_key,session_hash,ip_hash,input_hash)
 values(p_request_key,p_session_hash,p_ip_hash,p_input_hash) returning r.receipt_id,r.state,false;
end; $$;

create or replace function public.alpha_ask_illustration_settle(p_receipt_id uuid,p_state text,p_actual_usd numeric,p_provider_id text,p_output_hash text,p_input_tokens integer,p_output_tokens integer)
returns boolean language plpgsql security invoker set search_path='' as $$
begin
 if p_state not in ('SETTLED','UNKNOWN','AUTH_REJECTED','PROVIDER_LIMIT_REJECTED') then return false;end if;
 if p_state='SETTLED' and (p_actual_usd is null or p_actual_usd<0 or p_provider_id is null or length(p_provider_id) not between 1 and 180 or p_output_hash is null or p_output_hash !~ '^[0-9a-f]{64}$' or p_input_tokens is null or p_input_tokens<0 or p_output_tokens is null or p_output_tokens<=0) then return false;end if;
 if p_state in ('AUTH_REJECTED','PROVIDER_LIMIT_REJECTED') and (p_actual_usd is not null or p_provider_id is null or p_provider_id !~ '^req_[A-Za-z0-9_-]+$' or p_output_hash is not null or p_input_tokens is not null or p_output_tokens is not null) then return false;end if;
 update public.alpha_ask_illustration_receipts set state=p_state,actual_usd=case when p_state='SETTLED' then p_actual_usd end,provider_id=p_provider_id,output_hash=p_output_hash,input_tokens=p_input_tokens,output_tokens=p_output_tokens,settled_at=now(),
 review_note=case when p_state='AUTH_REJECTED' then 'Provider HTTP 401; authentication rejected before generation; actual charge not independently verified' when p_state='PROVIDER_LIMIT_REJECTED' then 'Provider rejected request due to an enforced spend or quota limit; actual charge not independently verified' else null end
 where receipt_id=p_receipt_id and state='RESERVED';
 return found;
end;$$;

commit;
