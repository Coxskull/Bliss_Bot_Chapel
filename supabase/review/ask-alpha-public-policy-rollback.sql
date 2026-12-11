-- Observed production reserve definition, 2026-12-11. Review-only rollback
-- restores prior text policy. Keep every receipt and reconciliation evidence.
begin;
drop view if exists public.alpha_ask_alpha_usage_status;
CREATE OR REPLACE FUNCTION public.alpha_ask_alpha_reserve(p_request_key uuid, p_session_hash text, p_ip_hash text, p_input_hash text, p_audience text, p_notice_version text, p_marketing_opt_in boolean)
 RETURNS TABLE(receipt_id uuid, state text, is_replay boolean)
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO ''
AS $function$
DECLARE
 existing public.alpha_ask_alpha_turns%ROWTYPE;
 cfg public.alpha_ask_alpha_settings%ROWTYPE;
 utc_day timestamptz := date_trunc('day',now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
 utc_month timestamptz := date_trunc('month',now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
 today_usd numeric(12,6);
 month_usd numeric(12,6);
BEGIN
 PERFORM pg_catalog.pg_advisory_xact_lock(2941,20);
 IF p_request_key IS NULL OR p_session_hash !~ '^[0-9a-f]{64}$' OR
    p_ip_hash !~ '^[0-9a-f]{64}$' OR p_input_hash !~ '^[0-9a-f]{64}$' OR
    p_audience NOT IN ('advertiser','creator','support','general') OR
    p_notice_version <> 'AGM-ASK-ALPHA-AI-2026-11-08' OR p_marketing_opt_in IS NULL
 THEN RAISE EXCEPTION 'INVALID_ASK_ALPHA_REQUEST' USING ERRCODE='22023'; END IF;
 SELECT * INTO existing FROM public.alpha_ask_alpha_turns WHERE request_key=p_request_key;
 IF FOUND THEN
   IF existing.session_hash <> p_session_hash OR existing.input_hash <> p_input_hash
   THEN RAISE EXCEPTION 'IDEMPOTENCY_CONFLICT' USING ERRCODE='23505'; END IF;
   RETURN QUERY SELECT existing.id, existing.state, true;
   RETURN;
 END IF;
 SELECT * INTO cfg FROM public.alpha_ask_alpha_settings WHERE id=1 FOR UPDATE;
 IF NOT FOUND OR cfg.enabled IS DISTINCT FROM true OR
    cfg.metered_month IS DISTINCT FROM (utc_month AT TIME ZONE 'UTC')::date OR
    cfg.verified_at IS NULL OR cfg.verified_at > now()+interval '5 minutes' OR
    (cfg.verified_at < now()-interval '24 hours' AND NOT (
      clock_timestamp() >= '2026-11-27 04:20:56+00'::timestamptz AND
      clock_timestamp() < '2026-11-28 04:20:56+00'::timestamptz
    ))
 THEN RAISE EXCEPTION 'ASK_ALPHA_METERING_NOT_VERIFIED' USING ERRCODE='P0001'; END IF;
 -- Owner-approved bounded activation: the meter remains stale and truthful.
 IF cfg.verified_at < now()-interval '24 hours' THEN
   IF (SELECT coalesce(sum(greatest(0.010000,coalesce(t.reserved_usd,0),coalesce(t.actual_usd,0))),0)
       FROM public.alpha_ask_alpha_turns t
       WHERE t.created_at >= '2026-11-27 04:20:56+00'::timestamptz) + 0.010000 > 0.100000
   THEN RAISE EXCEPTION 'ASK_ALPHA_BUDGET_EXHAUSTED' USING ERRCODE='P0001'; END IF;
 END IF;
 IF EXISTS(SELECT 1 FROM public.alpha_ask_alpha_turns t WHERE t.state='UNKNOWN')
 THEN RAISE EXCEPTION 'ASK_ALPHA_UNRECONCILED_USAGE' USING ERRCODE='P0001'; END IF;
 IF (SELECT count(*) FROM public.alpha_ask_alpha_turns WHERE ip_hash=p_ip_hash AND
      created_at >= now()-interval '1 hour') >= 6 OR
    (SELECT count(*) FROM public.alpha_ask_alpha_turns WHERE session_hash=p_session_hash AND
      created_at >= utc_day) >= 12 OR
    (SELECT count(*) FROM public.alpha_ask_alpha_turns WHERE created_at >= utc_day) >= 100 OR
    (SELECT count(*) FROM public.alpha_ask_alpha_turns t WHERE t.state='RESERVED') >= 5 OR
    (SELECT count(*) FROM public.alpha_ask_alpha_turns t WHERE t.session_hash=p_session_hash AND
      t.state='RESERVED') >= 1
 THEN RAISE EXCEPTION 'ASK_ALPHA_RATE_LIMITED' USING ERRCODE='P0001'; END IF;
 SELECT coalesce(sum(CASE WHEN t.state='SETTLED' THEN greatest(t.actual_usd,0)
                   ELSE t.reserved_usd END),0)
 INTO today_usd FROM public.alpha_ask_alpha_turns t WHERE t.created_at>=utc_day;
 SELECT coalesce(sum(CASE WHEN t.state='SETTLED' THEN greatest(t.actual_usd,0)
                   ELSE t.reserved_usd END),0)
 INTO month_usd FROM public.alpha_ask_alpha_turns t WHERE t.created_at>=utc_month;
 IF today_usd+0.010000>1.000000 OR
    month_usd+cfg.externally_billed_usd+0.010000>9.000000
 THEN RAISE EXCEPTION 'ASK_ALPHA_BUDGET_EXHAUSTED' USING ERRCODE='P0001'; END IF;
 INSERT INTO public.alpha_ask_alpha_turns
  (request_key,session_hash,ip_hash,input_hash,audience,notice_version,marketing_opt_in)
 VALUES(p_request_key,p_session_hash,p_ip_hash,p_input_hash,p_audience,
        p_notice_version,p_marketing_opt_in)
 RETURNING id INTO receipt_id;
 state := 'RESERVED'; is_replay := false;
 RETURN NEXT;
END; $function$;
revoke all on function public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean) from public,anon,authenticated,service_role;
grant execute on function public.alpha_ask_alpha_reserve(uuid,text,text,text,text,text,boolean) to service_role;
drop trigger if exists alpha_ask_alpha_shared_project_guard on public.alpha_ask_alpha_turns;
create trigger alpha_ask_alpha_shared_project_guard before insert on public.alpha_ask_alpha_turns
 for each row execute function public.alpha_ask_alpha_shared_project_guard();
commit;
