-- Disposable local schema from observed production column/constraint metadata.
\set ON_ERROR_STOP on
create table public.alpha_ask_alpha_settings(
 id integer primary key default 1 check(id=1),enabled boolean not null default false,
 metered_month date,externally_billed_usd numeric not null default 0 check(externally_billed_usd>=0),
 verified_at timestamptz,updated_at timestamptz not null default now());
create table public.alpha_ask_alpha_turns(
 id uuid primary key default gen_random_uuid(),request_key uuid unique not null,
 session_hash text not null check(session_hash ~ '^[a-f0-9]{64}$'),
 ip_hash text not null check(ip_hash ~ '^[a-f0-9]{64}$'),
 input_hash text not null check(input_hash ~ '^[a-f0-9]{64}$'),
 audience text not null check(audience in ('advertiser','creator','support','general')),
 notice_version text not null check(notice_version='AGM-ASK-ALPHA-AI-2026-11-08'),
 ai_processing_consent boolean not null default true check(ai_processing_consent=true),
 consent_recorded_at timestamptz not null default now(),marketing_opt_in boolean not null default false,
 state text not null default 'RESERVED' check(state in ('RESERVED','SETTLED','UNKNOWN')),
 model text not null default 'gpt-6-luna' check(model='gpt-6-luna'),
 reserved_usd numeric not null default .01 check(reserved_usd=.01),
 actual_usd numeric check(actual_usd>=0),input_tokens integer check(input_tokens>=0),output_tokens integer check(output_tokens>=0),
 provider_request_id text check(length(provider_request_id)<=180),output_hash text check(output_hash ~ '^[a-f0-9]{64}$'),
 created_at timestamptz not null default now(),finished_at timestamptz,
 check(state<>'SETTLED' or (actual_usd is not null and input_tokens is not null and output_tokens is not null
 and provider_request_id is not null and output_hash is not null)));
alter table public.alpha_ask_alpha_settings enable row level security;
alter table public.alpha_ask_alpha_turns enable row level security;
revoke all on public.alpha_ask_alpha_settings,public.alpha_ask_alpha_turns from public,anon,authenticated,service_role;
grant select on public.alpha_ask_alpha_settings to service_role;
grant select,insert,update on public.alpha_ask_alpha_turns to service_role;
insert into public.alpha_ask_alpha_settings values(1,true,date '2026-11-01',50,now()-interval '10 days',now());

-- Observed existing settle RPC, left unchanged by this policy migration.
CREATE OR REPLACE FUNCTION public.alpha_ask_alpha_settle(p_receipt_id uuid, p_state text, p_provider_request_id text, p_output_hash text, p_input_tokens integer, p_output_tokens integer, p_actual_usd numeric)
 RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path TO '' AS $function$
DECLARE r public.alpha_ask_alpha_turns%ROWTYPE;
BEGIN
 PERFORM pg_catalog.pg_advisory_xact_lock(2941,20);
 SELECT * INTO r FROM public.alpha_ask_alpha_turns WHERE id=p_receipt_id FOR UPDATE;
 IF NOT FOUND OR r.state<>'RESERVED' OR p_state NOT IN ('SETTLED','UNKNOWN')
 THEN RETURN false; END IF;
 IF p_state='SETTLED' AND
    (p_actual_usd IS NULL OR p_actual_usd<0 OR p_actual_usd>r.reserved_usd OR
     p_input_tokens IS NULL OR p_output_tokens IS NULL OR
     p_input_tokens<0 OR p_output_tokens<0 OR
     p_provider_request_id IS NULL OR length(p_provider_request_id)>180 OR
     p_output_hash !~ '^[0-9a-f]{64}$')
 THEN RETURN false; END IF;
 UPDATE public.alpha_ask_alpha_turns SET
  state=p_state,
  provider_request_id=CASE WHEN p_state='SETTLED' THEN p_provider_request_id ELSE NULL END,
  output_hash=CASE WHEN p_state='SETTLED' THEN p_output_hash ELSE NULL END,
  input_tokens=CASE WHEN p_state='SETTLED' THEN p_input_tokens ELSE NULL END,
  output_tokens=CASE WHEN p_state='SETTLED' THEN p_output_tokens ELSE NULL END,
  actual_usd=CASE WHEN p_state='SETTLED' THEN p_actual_usd ELSE NULL END,
  finished_at=now()
 WHERE id=p_receipt_id;
 RETURN true;
END; $function$;
revoke all on function public.alpha_ask_alpha_settle(uuid,text,text,text,integer,integer,numeric) from public,anon,authenticated,service_role;
grant execute on function public.alpha_ask_alpha_settle(uuid,text,text,text,integer,integer,numeric) to service_role;
\ir ../supabase/review/ask-alpha-illustration-metering.sql
\ir ../supabase/review/ask-alpha-shared-project-budget.sql
\ir ../supabase/review/ask-alpha-auth-rejection-recovery.sql
\ir ../supabase/review/ask-alpha-generation-count-removal.sql
\ir ../supabase/review/ask-alpha-provider-spend-limit.sql
\ir ../supabase/review/ask-alpha-batch-reservation.sql
\ir ../supabase/review/ask-alpha-public-policy-rollback.sql
