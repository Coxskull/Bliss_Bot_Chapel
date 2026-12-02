-- Disposable database fixture after shared project accounting acceptance.
\set ON_ERROR_STOP on
truncate public.alpha_ask_illustration_receipts,public.alpha_ask_alpha_turns;
update public.alpha_ask_alpha_settings set externally_billed_usd=0;
\ir ../supabase/review/ask-alpha-auth-rejection-recovery.sql
set role service_role;
do $$
declare first_receipt uuid;next_receipt uuid;blocked boolean:=false;
begin
 select receipt_id into first_receipt from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000031',repeat('a',64),repeat('b',64),repeat('c',64));
 if public.alpha_ask_illustration_settle(first_receipt,'AUTH_REJECTED',0,'req_fake',null,null,null) then raise exception 'REJECTION_MUST_NOT_FABRICATE_COST'; end if;
 if not public.alpha_ask_illustration_settle(first_receipt,'AUTH_REJECTED',null,'req_fixture_401',null,null,null) then raise exception 'AUTH_REJECTION_NOT_RECORDED'; end if;
 select receipt_id into next_receipt from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000032',repeat('a',64),repeat('b',64),repeat('c',64));
 if not public.alpha_ask_illustration_settle(next_receipt,'AUTH_REJECTED',null,'req_fixture_401_second',null,null,null) then raise exception 'SECOND_REJECTION_NOT_RECORDED'; end if;
 begin
 perform public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000033',repeat('a',64),repeat('b',64),repeat('c',64));
 exception when raise_exception then if sqlerrm='IMAGE_AUTH_REPAIR_REQUIRED' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'AUTH_RETRY_CEILING_NOT_ENFORCED';end if;
end$$;
reset role;
select 'ASK_ALPHA_AUTH_REJECTION_RECOVERY_PASS' as result;
