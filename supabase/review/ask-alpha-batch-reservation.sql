-- REVIEW ONLY. Requires isolated acceptance and explicit production migration authorization.
-- Durable exact-input authority in the existing image metering database.
-- No provider submission, credential, prompt, image bytes or model substitution.
begin;
create table public.alpha_ask_illustration_batches (
 input_digest text primary key check(input_digest ~ '^[a-f0-9]{64}$'),
 model text not null default 'gpt-image-2.6-flare' check(model='gpt-image-2.6-flare'),
 quality text not null default 'medium' check(quality='medium'),
 item_count integer not null check(item_count between 1 and 20),
 approval_evidence_sha256 text not null check(approval_evidence_sha256 ~ '^[a-f0-9]{64}$'),
 max_cost_micro_usd bigint not null check(max_cost_micro_usd>=item_count::bigint*6600 and max_cost_micro_usd<=1000000000),
 expires_at timestamptz not null,
 state text not null default 'APPROVED' check(state in ('APPROVED','RESERVED','BOUND')),
 request_key uuid unique,
 provider_batch_id text unique check(provider_batch_id ~ '^batch_[A-Za-z0-9_-]{4,120}$'),
 reserved_at timestamptz,
 check((state='APPROVED' and request_key is null and provider_batch_id is null and reserved_at is null)
 or (state='RESERVED' and request_key is not null and provider_batch_id is null and reserved_at is not null)
 or (state='BOUND' and request_key is not null and provider_batch_id is not null and reserved_at is not null))
);
alter table public.alpha_ask_illustration_batches enable row level security;
revoke all on public.alpha_ask_illustration_batches from public,anon,authenticated,service_role;
-- Only database owner can record exact cost authority; service role cannot grant itself approval.
-- Existing image serialization lock: unresolved batch blocks new normal image reservations.
create function public.alpha_ask_illustration_batch_guard()
returns trigger language plpgsql security definer set search_path='' as $$
begin
 perform pg_catalog.pg_advisory_xact_lock(84109271);
 if exists(select 1 from public.alpha_ask_illustration_batches b where b.state in ('RESERVED','BOUND'))
 then raise exception 'UNRECONCILED_BATCH_USAGE';end if;
 return new;
end;$$;
revoke all on function public.alpha_ask_illustration_batch_guard() from public,anon,authenticated,service_role;
create trigger alpha_ask_illustration_batch_guard before insert on public.alpha_ask_illustration_receipts
 for each row execute function public.alpha_ask_illustration_batch_guard();
create function public.alpha_ask_batch_reserve(p_input_digest text,p_request_key uuid,p_item_count integer)
returns table(state text,is_replay boolean,provider_batch_id text,max_cost_micro_usd bigint)
language plpgsql security definer set search_path='' as $$
declare b public.alpha_ask_illustration_batches%rowtype;
begin
 if p_input_digest is null or p_input_digest !~ '^[a-f0-9]{64}$' or p_request_key is null or p_item_count is null or p_item_count not between 1 and 20
 then raise exception 'BATCH_INVALID';end if;
 perform pg_catalog.pg_advisory_xact_lock(84109271);
 select * into b from public.alpha_ask_illustration_batches x where x.input_digest=p_input_digest for update;
 if not found or b.item_count<>p_item_count then raise exception 'BATCH_AUTHORITY_REQUIRED';end if;
 if b.state<>'APPROVED' then
  -- Recovery only. No repeat gets a fresh dispatch entitlement, even after expiry.
  return query select b.state,true,b.provider_batch_id,b.max_cost_micro_usd;return;
 end if;
 if b.expires_at<=pg_catalog.now() then raise exception 'BATCH_AUTHORITY_EXPIRED';end if;
 if exists(select 1 from public.alpha_ask_illustration_batches x where x.state in ('RESERVED','BOUND'))
 or exists(select 1 from public.alpha_ask_illustration_receipts r where r.state in ('RESERVED','UNKNOWN'))
 then raise exception 'UNRECONCILED_IMAGE_OR_BATCH_USAGE';end if;
 if (select count(*) from public.alpha_ask_illustration_receipts r where r.created_at>=pg_catalog.date_trunc('day',pg_catalog.now(),'UTC') and r.state='AUTH_REJECTED')>=2
 then raise exception 'IMAGE_AUTH_REPAIR_REQUIRED';end if;
 if exists(select 1 from public.alpha_ask_illustration_receipts r where r.state='PROVIDER_LIMIT_REJECTED' and r.settled_at>pg_catalog.now()-interval '60 seconds')
 then raise exception 'IMAGE_PROVIDER_LIMIT_COOLDOWN';end if;
 update public.alpha_ask_illustration_batches x set state='RESERVED',request_key=p_request_key,reserved_at=pg_catalog.now() where x.input_digest=p_input_digest;
 return query select 'RESERVED'::text,false,null::text,b.max_cost_micro_usd;
end;$$;
create function public.alpha_ask_batch_bind(p_input_digest text,p_request_key uuid,p_provider_batch_id text)
returns boolean language plpgsql security definer set search_path='' as $$
declare b public.alpha_ask_illustration_batches%rowtype;
begin
 if p_provider_batch_id is null or p_provider_batch_id !~ '^batch_[A-Za-z0-9_-]{4,120}$' then return false;end if;
 perform pg_catalog.pg_advisory_xact_lock(84109271);
 select * into b from public.alpha_ask_illustration_batches x where x.input_digest=p_input_digest for update;
 if not found or p_request_key is null or b.request_key is distinct from p_request_key then return false;end if;
 if b.state='BOUND' then return b.provider_batch_id=p_provider_batch_id;end if;
 if b.state<>'RESERVED' then return false;end if;
 update public.alpha_ask_illustration_batches x set state='BOUND',provider_batch_id=p_provider_batch_id where x.input_digest=p_input_digest;
 return true;
end;$$;
create function public.alpha_ask_batch_find(p_input_digest text)
returns table(state text,provider_batch_id text)
language sql stable security definer set search_path='' as $$
 select b.state,b.provider_batch_id from public.alpha_ask_illustration_batches b where b.input_digest=p_input_digest and b.state in ('RESERVED','BOUND');
$$;
revoke all on function public.alpha_ask_batch_reserve(text,uuid,integer),public.alpha_ask_batch_bind(text,uuid,text),public.alpha_ask_batch_find(text) from public,anon,authenticated,service_role;
grant execute on function public.alpha_ask_batch_reserve(text,uuid,integer),public.alpha_ask_batch_bind(text,uuid,text),public.alpha_ask_batch_find(text) to service_role;
-- No release/settlement transition yet. Ambiguous submission or unknown costs stay held.
commit;
