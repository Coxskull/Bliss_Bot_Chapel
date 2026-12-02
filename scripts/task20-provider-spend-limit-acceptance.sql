-- Disposable fixture: prove only the image lane sheds application dollar caps.
\set ON_ERROR_STOP on
truncate public.alpha_ask_illustration_receipts,public.alpha_ask_alpha_turns;
\ir ../supabase/review/ask-alpha-provider-spend-limit.sql
set role service_role;
do $$
declare rid uuid;blocked boolean:=false;
begin
 for i in 1..12 loop
  select receipt_id into rid from public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));
  if not public.alpha_ask_illustration_settle(rid,'SETTLED',.85,'req_fixture_'||i,repeat('d',64),44,158) then raise exception 'PROVIDER_METERING_FAILED';end if;
 end loop;
 select receipt_id into rid from public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));
 if not public.alpha_ask_illustration_settle(rid,'PROVIDER_LIMIT_REJECTED',null,'req_fixture_limit',null,null,null) then raise exception 'PROVIDER_REJECTION_NOT_RECORDED';end if;
 begin
  perform public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));
 exception when raise_exception then if sqlerrm='IMAGE_PROVIDER_LIMIT_COOLDOWN' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'PROVIDER_LIMIT_COOLDOWN_MISSING';end if;
end$$;
reset role;
do $$
begin
 if not exists(select 1 from pg_trigger where tgname='alpha_ask_alpha_shared_project_guard' and not tgisinternal) then raise exception 'TEXT_GUARD_REMOVED';end if;
 if exists(select 1 from pg_trigger where tgname='alpha_ask_illustration_shared_project_guard' and not tgisinternal) then raise exception 'IMAGE_CAP_RETAINED';end if;
end$$;
select 'ASK_ALPHA_PROVIDER_SPEND_LIMIT_PASS' as result;
