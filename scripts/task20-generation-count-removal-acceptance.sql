-- Isolated fixture: no production data, no paid calls.
\set ON_ERROR_STOP on
truncate public.alpha_ask_illustration_receipts,public.alpha_ask_alpha_turns;
\ir ../supabase/review/ask-alpha-generation-count-removal.sql
set role service_role;
do $$
declare rid uuid;
begin
 select receipt_id into rid from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000041',repeat('a',64),repeat('b',64),repeat('c',64));
 if not public.alpha_ask_illustration_settle(rid,'SETTLED',.00496,'req_fixture_one',repeat('d',64),44,158) then raise exception 'FIRST_SETTLE_FAILED';end if;
 select receipt_id into rid from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000042',repeat('a',64),repeat('b',64),repeat('c',64));
 if not public.alpha_ask_illustration_settle(rid,'SETTLED',.00496,'req_fixture_two',repeat('e',64),44,158) then raise exception 'SECOND_SETTLE_FAILED';end if;
 select receipt_id into rid from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000043',repeat('a',64),repeat('b',64),repeat('c',64));
 if rid is null then raise exception 'REPEAT_VISITOR_GENERATION_BLOCKED';end if;
end$$;
reset role;
select 'ASK_ALPHA_REPEAT_GENERATION_PASS' as result;
