-- Owner-authorized reuse of existing OpenAI project.
-- No new provider project, credential, billing ceiling or public database grants.
-- The image pilot's $1 lifetime / $0.20 UTC daily caps remain in its existing RPC.
-- The existing text RPC retains its current-month verified-meter and $1 daily gates.
begin;
create function public.alpha_ask_alpha_shared_project_guard()
returns trigger language plpgsql security invoker set search_path='' as $$
declare
 utc_month timestamptz := pg_catalog.date_trunc('month',pg_catalog.now(),'UTC');
 cfg public.alpha_ask_alpha_settings%rowtype;
 text_usd numeric;
 image_usd numeric;
 external_usd numeric;
 requested_usd numeric;
begin
 -- Same transaction lock as the existing text reserve RPC: both lanes serialize.
 perform pg_catalog.pg_advisory_xact_lock(2941,20);
 select * into cfg from public.alpha_ask_alpha_settings where id=1;
 if not found then raise exception 'ASK_ALPHA_SHARED_METER_MISSING' using errcode='P0001'; end if;
 select coalesce(sum(case when t.state='SETTLED' then greatest(coalesce(t.actual_usd,0),0)
 else greatest(coalesce(t.reserved_usd,0),coalesce(t.actual_usd,0),0) end),0)
 into text_usd from public.alpha_ask_alpha_turns t where t.created_at>=utc_month;
 -- Count the full image reservation even after settlement; never credit spend twice.
 select coalesce(sum(greatest(r.reserved_usd,coalesce(r.actual_usd,0))),0)
 into image_usd from public.alpha_ask_illustration_receipts r where r.created_at>=utc_month;
 -- Never treat last month's provider readback as current-month spend.
 -- The separately owner-approved, $1 lifetime image pilot may run while text is
 -- held by its unchanged monthly verification gate. Combined APP reservations
 -- remain capped at $9, not a claim of verified external provider billing.
 external_usd := case when cfg.metered_month=(utc_month at time zone 'UTC')::date
 then greatest(coalesce(cfg.externally_billed_usd,0),0) else 0 end;
 requested_usd := greatest(coalesce(new.reserved_usd,0),coalesce(new.actual_usd,0),0);
 if requested_usd <= 0 or text_usd+image_usd+external_usd+requested_usd>9.00
 then raise exception 'ASK_ALPHA_SHARED_PROJECT_LIMIT' using errcode='P0001'; end if;
 return new;
end;$$;
revoke all on function public.alpha_ask_alpha_shared_project_guard() from public,anon,authenticated;
grant execute on function public.alpha_ask_alpha_shared_project_guard() to service_role;
create trigger alpha_ask_alpha_shared_project_guard
 before insert on public.alpha_ask_alpha_turns
 for each row execute function public.alpha_ask_alpha_shared_project_guard();
create trigger alpha_ask_illustration_shared_project_guard
 before insert on public.alpha_ask_illustration_receipts
 for each row execute function public.alpha_ask_alpha_shared_project_guard();
commit;
