-- Manual reviewed receipt reconciliation, never a provider call or automatic retry.
-- Verify the intended project and exact provider receipt independently before use.
\set ON_ERROR_STOP on
begin;
set local lock_timeout='5s';
set local statement_timeout='15s';
select set_config('alpha.chat.confirm',:'confirm',true),
 set_config('alpha.chat.receipt',:'receipt_id',true),
 set_config('alpha.chat.provider',:'provider_request_id',true),
 set_config('alpha.chat.output',:'output_hash',true),
 set_config('alpha.chat.input_tokens',:'input_tokens',true),
 set_config('alpha.chat.output_tokens',:'output_tokens',true),
 set_config('alpha.chat.actual',:'actual_usd',true),
 set_config('alpha.chat.evidence',:'evidence_sha256',true);
do $$
declare r public.alpha_ask_alpha_turns%rowtype;
 amount numeric;input_count integer;output_count integer;
begin
 if current_user<>'postgres' or session_user<>'postgres'
 or current_setting('alpha.chat.confirm')<>'VERIFIED_PROVIDER_RECEIPT'
 then raise exception 'REVIEWED_RECEIPT_ADMIN_REQUIRED';end if;
 if current_setting('alpha.chat.actual') !~ '^[0-9]{1,7}(\.[0-9]{1,8})?$'
 or current_setting('alpha.chat.input_tokens') !~ '^[0-9]{1,9}$'
 or current_setting('alpha.chat.output_tokens') !~ '^[0-9]{1,9}$'
 or current_setting('alpha.chat.provider') !~ '^[A-Za-z0-9_-]{1,180}$'
 or current_setting('alpha.chat.output') !~ '^[a-f0-9]{64}$'
 or current_setting('alpha.chat.evidence') !~ '^[a-f0-9]{64}$'
 then raise exception 'INVALID_RECONCILIATION_EVIDENCE';end if;
 amount:=current_setting('alpha.chat.actual')::numeric;
 input_count:=current_setting('alpha.chat.input_tokens')::integer;
 output_count:=current_setting('alpha.chat.output_tokens')::integer;
 select * into r from public.alpha_ask_alpha_turns where id=current_setting('alpha.chat.receipt')::uuid for update;
 if not found or r.state<>'UNKNOWN' then raise exception 'UNKNOWN_RECEIPT_REQUIRED';end if;
 update public.alpha_ask_alpha_turns set state='SETTLED',actual_usd=amount,
 input_tokens=input_count,output_tokens=output_count,
 provider_request_id=current_setting('alpha.chat.provider'),output_hash=current_setting('alpha.chat.output'),
 reconciliation_evidence_sha256=current_setting('alpha.chat.evidence'),reconciled_at=pg_catalog.now(),
 finished_at=coalesce(finished_at,pg_catalog.now()) where id=r.id;
end;$$;
commit;
