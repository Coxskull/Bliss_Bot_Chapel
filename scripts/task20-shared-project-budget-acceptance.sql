-- Disposable fixture only; run after the original illustration ledger acceptance.
\set ON_ERROR_STOP on
create table public.alpha_ask_alpha_settings(id integer primary key,metered_month date,externally_billed_usd numeric);
create table public.alpha_ask_alpha_turns(created_at timestamptz default now(),state text default 'RESERVED',reserved_usd numeric default .01,actual_usd numeric);
insert into public.alpha_ask_alpha_settings values(1,(date_trunc('month',now(),'UTC') at time zone 'UTC')::date,.01);
grant select on public.alpha_ask_alpha_settings to service_role;
grant select,insert on public.alpha_ask_alpha_turns to service_role;
\ir ../supabase/review/ask-alpha-shared-project-budget.sql
truncate public.alpha_ask_illustration_receipts;
insert into public.alpha_ask_alpha_turns(state,reserved_usd,actual_usd) values('SETTLED',.01,8.90);
set role service_role;
do $$
declare blocked boolean:=false;
begin
 begin
 perform public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000021',repeat('a',64),repeat('b',64),repeat('c',64));
 exception when raise_exception then if sqlerrm='ASK_ALPHA_SHARED_PROJECT_LIMIT' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'SHARED_IMAGE_LIMIT_NOT_ENFORCED';end if;
end$$;
reset role;
truncate public.alpha_ask_alpha_turns;
insert into public.alpha_ask_alpha_turns(state,reserved_usd,actual_usd) values('SETTLED',.01,8.88);
set role service_role;
select receipt_id,state from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000022',repeat('a',64),repeat('b',64),repeat('c',64));
insert into public.alpha_ask_alpha_turns(reserved_usd) values(.01);
do $$
declare blocked boolean:=false;
begin
 begin insert into public.alpha_ask_alpha_turns(reserved_usd) values(.01);
 exception when raise_exception then if sqlerrm='ASK_ALPHA_SHARED_PROJECT_LIMIT' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'SHARED_TEXT_LIMIT_NOT_ENFORCED';end if;
end$$;
reset role;
select 'ASK_ALPHA_SHARED_PROJECT_BUDGET_PASS' as result;
