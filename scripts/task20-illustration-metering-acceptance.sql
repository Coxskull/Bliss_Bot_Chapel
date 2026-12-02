-- Disposable PostgreSQL acceptance only. No production connection.
\set ON_ERROR_STOP on
do $$begin
 if has_table_privilege('anon','public.alpha_ask_illustration_receipts','SELECT') or has_table_privilege('authenticated','public.alpha_ask_illustration_receipts','INSERT') or has_function_privilege('anon','public.alpha_ask_illustration_reserve(uuid,text,text,text)','EXECUTE') or has_function_privilege('authenticated','public.alpha_ask_illustration_settle(uuid,text,numeric,text,text,integer,integer)','EXECUTE') then raise exception 'PUBLIC_ACCESS';end if;
end$$;
set role service_role;
do $$
declare a record;b record;c record; blocked boolean;
begin
 select * into a from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000001',repeat('a',64),repeat('b',64),repeat('c',64));
 if a.receipt_id is null or a.state<>'RESERVED' or a.is_replay then raise exception 'FIRST_RESERVATION';end if;
 select * into b from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000001',repeat('a',64),repeat('b',64),repeat('c',64));
 if b.receipt_id<>a.receipt_id or not b.is_replay then raise exception 'REPLAY';end if;
 blocked:=false;begin perform public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000002',repeat('d',64),repeat('e',64),repeat('f',64));exception when raise_exception then if sqlerrm='UNRECONCILED_IMAGE_USAGE' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'RESERVED_HOLD';end if;
 if not public.alpha_ask_illustration_settle(a.receipt_id,'SETTLED',.0061,'req_fixture',repeat('f',64),20,200) then raise exception 'SETTLEMENT';end if;
 if public.alpha_ask_illustration_settle(a.receipt_id,'SETTLED',.0061,'req_fixture',repeat('f',64),20,200) then raise exception 'DUPLICATE_SETTLEMENT';end if;
 blocked:=false;begin perform public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000003',repeat('a',64),repeat('e',64),repeat('f',64));exception when raise_exception then if sqlerrm='IMAGE_PILOT_LIMIT' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'SESSION_LIMIT';end if;
 select * into c from public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000002',repeat('d',64),repeat('e',64),repeat('f',64));
 if c.state<>'RESERVED' or c.is_replay then raise exception 'SECOND_RESERVATION';end if;
 if not public.alpha_ask_illustration_settle(c.receipt_id,'UNKNOWN',null,null,null,null,null) then raise exception 'UNKNOWN_SETTLEMENT';end if;
 blocked:=false;begin perform public.alpha_ask_illustration_reserve('00000000-0000-4000-8000-000000000004',repeat('1',64),repeat('2',64),repeat('3',64));exception when raise_exception then if sqlerrm='UNRECONCILED_IMAGE_USAGE' then blocked:=true;else raise;end if;end;
 if not blocked then raise exception 'UNKNOWN_HOLD';end if;
end$$;
reset role;
select 'ASK_ALPHA_ILLUSTRATION_SQL_PASS' as result;
