-- Disposable fixture only, run after existing provider-limit acceptance.
\set ON_ERROR_STOP on
truncate public.alpha_ask_illustration_receipts;
\ir ../supabase/review/ask-alpha-batch-reservation.sql
insert into public.alpha_ask_illustration_batches(input_digest,item_count,approval_evidence_sha256,max_cost_micro_usd,expires_at)
 values(repeat('a',64),2,repeat('f',64),13200,now()+interval '1 hour'),
 (repeat('b',64),1,repeat('f',64),6600,now()+interval '1 hour'),
 (repeat('c',64),1,repeat('f',64),6600,now()-interval '1 hour'),
 (repeat('e',64),1,repeat('f',64),6600,now()+interval '1 hour');
set role service_role;
do $$
declare k uuid:=gen_random_uuid(); r record; rid uuid;
begin
 if has_table_privilege(current_user,'public.alpha_ask_illustration_batches','INSERT') or has_table_privilege(current_user,'public.alpha_ask_illustration_batches','UPDATE') then raise exception 'SELF_APPROVAL';end if;
 begin perform public.alpha_ask_batch_reserve(repeat('d',64),k,1);raise exception 'EXPECTED_AUTHORITY_DENIAL';exception when raise_exception then if sqlerrm<>'BATCH_AUTHORITY_REQUIRED' then raise;end if;end;
 begin perform public.alpha_ask_batch_reserve(repeat('a',64),k,1);raise exception 'EXPECTED_COUNT_DENIAL';exception when raise_exception then if sqlerrm<>'BATCH_AUTHORITY_REQUIRED' then raise;end if;end;
 begin perform public.alpha_ask_batch_reserve(repeat('c',64),k,1);raise exception 'EXPECTED_EXPIRY_DENIAL';exception when raise_exception then if sqlerrm<>'BATCH_AUTHORITY_EXPIRED' then raise;end if;end;
 select receipt_id into rid from public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));
 begin perform public.alpha_ask_batch_reserve(repeat('a',64),k,2);raise exception 'EXPECTED_IMAGE_HOLD';exception when raise_exception then if sqlerrm<>'UNRECONCILED_IMAGE_OR_BATCH_USAGE' then raise;end if;end;
 if not public.alpha_ask_illustration_settle(rid,'SETTLED',.01,'req_batch_fixture',repeat('d',64),44,158) then raise exception 'IMAGE_SETTLEMENT_FAILED';end if;
 select * into r from public.alpha_ask_batch_reserve(repeat('a',64),k,2);
 if r.state<>'RESERVED' or r.is_replay or r.max_cost_micro_usd<>13200 then raise exception 'BATCH_RESERVE_FAILED';end if;
 select * into r from public.alpha_ask_batch_find(repeat('a',64));
 if r.state<>'RESERVED' or r.provider_batch_id is not null then raise exception 'UNKNOWN_SUBMISSION_NOT_HELD';end if;
 select * into r from public.alpha_ask_batch_reserve(repeat('a',64),gen_random_uuid(),2);
 if not r.is_replay or r.state<>'RESERVED' then raise exception 'DUPLICATE_DISPATCH';end if;
 begin perform public.alpha_ask_batch_reserve(repeat('b',64),gen_random_uuid(),1);raise exception 'EXPECTED_BATCH_HOLD';exception when raise_exception then if sqlerrm<>'UNRECONCILED_IMAGE_OR_BATCH_USAGE' then raise;end if;end;
 begin perform public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));raise exception 'EXPECTED_BATCH_GUARD';exception when raise_exception then if sqlerrm<>'UNRECONCILED_BATCH_USAGE' then raise;end if;end;
 if public.alpha_ask_batch_bind(repeat('a',64),gen_random_uuid(),'batch_wrong') then raise exception 'WRONG_BIND';end if;
 if not public.alpha_ask_batch_bind(repeat('a',64),k,'batch_fixture') then raise exception 'BIND_FAILED';end if;
 if not public.alpha_ask_batch_bind(repeat('a',64),k,'batch_fixture') or public.alpha_ask_batch_bind(repeat('a',64),k,'batch_other') then raise exception 'BIND_IMMUTABILITY';end if;
 select * into r from public.alpha_ask_batch_find(repeat('a',64));
 if r.state<>'BOUND' or r.provider_batch_id<>'batch_fixture' then raise exception 'RECOVERY_FAILED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_fixture','COMPLETED',1,repeat('f',64),12000,'PROVIDER_REPORTED') is not null then raise exception 'INCOMPLETE_RESULT_ACCEPTED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_other','COMPLETED',2,repeat('f',64),12000,'PROVIDER_REPORTED') is not null then raise exception 'WRONG_BATCH_ACCEPTED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_fixture','COMPLETED',2,repeat('f',64),12000,'NOT_REPORTED_BY_PROVIDER') is not null then raise exception 'INVENTED_COST_ACCEPTED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_fixture','COMPLETED',2,repeat('f',64),12000,'PROVIDER_REPORTED') is distinct from 'SETTLED' then raise exception 'SETTLEMENT_FAILED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_fixture','COMPLETED',2,repeat('f',64),12000,'PROVIDER_REPORTED') is distinct from 'SETTLED' then raise exception 'SETTLEMENT_REPLAY_FAILED';end if;
 if public.alpha_ask_batch_settle(repeat('a',64),'batch_fixture','COMPLETED',2,repeat('f',64),13000,'PROVIDER_REPORTED') is not null then raise exception 'SETTLEMENT_MUTATED';end if;
 select * into r from public.alpha_ask_batch_find(repeat('a',64));
 if r.state<>'SETTLED' or r.provider_batch_id<>'batch_fixture' then raise exception 'SETTLED_RECOVERY_FAILED';end if;
 select * into r from public.alpha_ask_batch_lookup('batch_fixture');
 if r.input_digest<>repeat('a',64) or r.state<>'SETTLED' or r.item_count<>2 or r.result_manifest_sha256<>repeat('f',64) then raise exception 'BATCH_LOOKUP_FAILED';end if;
 if exists(select 1 from public.alpha_ask_batch_lookup('batch_other')) then raise exception 'UNBOUND_BATCH_LOOKUP';end if;
 k:=gen_random_uuid();
 select * into r from public.alpha_ask_batch_reserve(repeat('b',64),k,1);
 if r.state<>'RESERVED' or r.is_replay then raise exception 'KNOWN_SETTLEMENT_DID_NOT_RELEASE_HOLD';end if;
 if not public.alpha_ask_batch_bind(repeat('b',64),k,'batch_unknown') then raise exception 'BIND_UNKNOWN_FAILED';end if;
 if public.alpha_ask_batch_settle(repeat('b',64),'batch_unknown','EXPIRED',1,repeat('e',64),null,'NOT_REPORTED_BY_PROVIDER') is distinct from 'REVIEW_REQUIRED' then raise exception 'UNKNOWN_COST_NOT_HELD';end if;
 begin perform public.alpha_ask_batch_reserve(repeat('e',64),gen_random_uuid(),1);raise exception 'EXPECTED_COST_HOLD';exception when raise_exception then if sqlerrm<>'UNRECONCILED_IMAGE_OR_BATCH_USAGE' then raise;end if;end;
 begin perform public.alpha_ask_illustration_reserve(gen_random_uuid(),repeat('a',64),repeat('b',64),repeat('c',64));raise exception 'EXPECTED_COST_GUARD';exception when raise_exception then if sqlerrm<>'UNRECONCILED_BATCH_USAGE' then raise;end if;end;
end$$;
reset role;
do $$begin
 if has_function_privilege('anon','public.alpha_ask_batch_reserve(text,uuid,integer)','EXECUTE') or has_function_privilege('authenticated','public.alpha_ask_batch_find(text)','EXECUTE') or has_function_privilege('anon','public.alpha_ask_batch_settle(text,text,text,integer,text,bigint,text)','EXECUTE') or has_function_privilege('authenticated','public.alpha_ask_batch_lookup(text)','EXECUTE') then raise exception 'PUBLIC_BATCH_ACCESS';end if;
end$$;
select 'ASK_ALPHA_BATCH_RESERVATION_PASS' as result;
