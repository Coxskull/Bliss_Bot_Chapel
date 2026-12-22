-- Issue #891 stage 7: custom-quote production orders and their append-only production lifecycle (schema "commercial").
-- Requires stages 2 and 5. Additive; nothing here manufactures, delivers, charges or contacts anyone.

-- One production order per offer, opened only on exactly one verified MATCHED settlement of that offer, with no held
-- payment attempt and no payment observation needing a staff decision, bound to the offer's stored customer terms.
CREATE TABLE commercial.custom_quote_production_orders(
 id uuid PRIMARY KEY,
 offer_id uuid NOT NULL UNIQUE REFERENCES commercial.custom_quote_acceptances(offer_id),
 settlement_outcome_id uuid NOT NULL UNIQUE REFERENCES commercial.custom_quote_receipt_outcomes(id),
 terms_sha256 char(64) NOT NULL CHECK(terms_sha256 ~ '^[0-9a-f]{64}$'),
 opened_by_subject varchar(200) NOT NULL CHECK(length(btrim(opened_by_subject))>0),
 idempotency_key varchar(120) NOT NULL CHECK(length(btrim(idempotency_key))>0),
 opened_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(opened_by_subject,idempotency_key)
);
CREATE FUNCTION commercial.check_production_order() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE o commercial.custom_quote_offers%ROWTYPE; s commercial.custom_quote_receipt_outcomes%ROWTYPE;
BEGIN
 SELECT * INTO o FROM commercial.custom_quote_offers WHERE id=NEW.offer_id;
 IF o.id IS NULL THEN RAISE EXCEPTION 'PRODUCTION_OFFER_NOT_FOUND'; END IF;
 PERFORM commercial.lock_quote(o.quote_id);
 SELECT * INTO s FROM commercial.custom_quote_receipt_outcomes WHERE id=NEW.settlement_outcome_id;
 IF s.id IS NULL OR s.offer_id<>NEW.offer_id OR s.outcome<>'MATCHED' THEN RAISE EXCEPTION 'PRODUCTION_SETTLEMENT_NOT_MATCHED'; END IF;
 IF (SELECT count(*) FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id=NEW.offer_id AND r.outcome='MATCHED')<>1
  THEN RAISE EXCEPTION 'PRODUCTION_SETTLEMENT_NOT_UNIQUE'; END IF;
 -- Informational only: an unpaid observation, or a re-observation of the very payment that settled the order.
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id=NEW.offer_id
           AND r.outcome NOT IN ('MATCHED','NOT_PAID')
           AND NOT (r.outcome='DUPLICATE' AND r.provider_payment_reference IS NOT DISTINCT FROM s.provider_payment_reference))
  THEN RAISE EXCEPTION 'PRODUCTION_PAYMENT_REVIEW_REQUIRED'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id
           WHERE i.offer_id=NEW.offer_id AND e.event='HELD_FOR_RECONCILIATION')
  THEN RAISE EXCEPTION 'PRODUCTION_PAYMENT_HELD'; END IF;
 IF NEW.terms_sha256 IS DISTINCT FROM (SELECT x->>'termsSha256' FROM jsonb_array_elements(o.cost_evidence) x WHERE x->>'kind'='CUSTOMER_TERMS' LIMIT 1)
  THEN RAISE EXCEPTION 'PRODUCTION_TERMS_MISMATCH'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_production_orders_check BEFORE INSERT ON commercial.custom_quote_production_orders FOR EACH ROW EXECUTE FUNCTION commercial.check_production_order();

-- The production lifecycle of an order, gap-free and in order:
--   BRIEF_RECORDED -> IN_PRODUCTION -> QA_PASSED (artifact digest) -> DELIVERED (the same artifact) -> CUSTOMER_ACCEPTED.
-- ON_HOLD may interrupt any stage before CUSTOMER_ACCEPTED; only RESUMED follows a hold. Every forward step and every
-- RESUMED re-checks, under the same per-quote lock as payment events and settlement observations, the SAME payment
-- predicate that opened the order: still exactly one MATCHED settlement (the order's own), no observation needing a
-- staff decision (same-payment DUPLICATE and NOT_PAID are informational), and no held payment attempt (for example a
-- later refund or dispute). ON_HOLD stays allowed. Payment holds are append-only and are never cleared here.
CREATE TABLE commercial.custom_quote_production_events(
 id uuid PRIMARY KEY,
 order_id uuid NOT NULL REFERENCES commercial.custom_quote_production_orders(id),
 sequence integer NOT NULL CHECK(sequence>=1),
 event varchar(40) NOT NULL CHECK(event IN ('BRIEF_RECORDED','IN_PRODUCTION','QA_PASSED','DELIVERED','CUSTOMER_ACCEPTED','ON_HOLD','RESUMED')),
 artifact_sha256 char(64) CHECK(artifact_sha256 IS NULL OR artifact_sha256 ~ '^[0-9a-f]{64}$'),
 reference varchar(200) CHECK(reference IS NULL OR length(btrim(reference))>0),
 recorded_by_subject varchar(200) NOT NULL CHECK(length(btrim(recorded_by_subject))>0),
 idempotency_key varchar(120) NOT NULL CHECK(length(btrim(idempotency_key))>0),
 recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(order_id,sequence),
 UNIQUE(recorded_by_subject,idempotency_key),
 CHECK((event IN ('QA_PASSED','DELIVERED'))=(artifact_sha256 IS NOT NULL))
);
CREATE FUNCTION commercial.check_production_event() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE po commercial.custom_quote_production_orders%ROWTYPE; last_seq integer; stage varchar(40); held boolean; qa char(64);
BEGIN
 SELECT * INTO po FROM commercial.custom_quote_production_orders WHERE id=NEW.order_id;
 IF po.id IS NULL THEN RAISE EXCEPTION 'PRODUCTION_ORDER_NOT_FOUND'; END IF;
 PERFORM commercial.lock_quote((SELECT quote_id FROM commercial.custom_quote_offers WHERE id=po.offer_id));
 SELECT coalesce(max(e.sequence),0) INTO last_seq FROM commercial.custom_quote_production_events e WHERE e.order_id=NEW.order_id;
 IF NEW.sequence<>last_seq+1 THEN RAISE EXCEPTION 'PRODUCTION_EVENT_NOT_SEQUENTIAL'; END IF;
 SELECT e.event INTO stage FROM commercial.custom_quote_production_events e
  WHERE e.order_id=NEW.order_id AND e.event NOT IN ('ON_HOLD','RESUMED') ORDER BY e.sequence DESC LIMIT 1;
 -- An order with no progress yet is stage NONE (never NULL: a NULL comparison would make every transition test NULL,
 -- which plpgsql treats as false, silently accepting any first event).
 stage := coalesce(stage, 'NONE');
 held := coalesce((SELECT e.event='ON_HOLD' FROM commercial.custom_quote_production_events e
  WHERE e.order_id=NEW.order_id AND e.event IN ('ON_HOLD','RESUMED') ORDER BY e.sequence DESC LIMIT 1), false);
 IF NEW.event='ON_HOLD' THEN
  IF held OR stage='CUSTOMER_ACCEPTED' THEN RAISE EXCEPTION 'PRODUCTION_EVENT_OUT_OF_ORDER'; END IF;
  RETURN NEW;
 END IF;
 IF NEW.event='RESUMED' THEN
  IF NOT held THEN RAISE EXCEPTION 'PRODUCTION_EVENT_OUT_OF_ORDER'; END IF;
 ELSIF held THEN RAISE EXCEPTION 'PRODUCTION_ON_HOLD';
 ELSIF NOT ((stage='NONE' AND NEW.event='BRIEF_RECORDED') OR (stage='BRIEF_RECORDED' AND NEW.event='IN_PRODUCTION')
         OR (stage='IN_PRODUCTION' AND NEW.event='QA_PASSED') OR (stage='QA_PASSED' AND NEW.event='DELIVERED')
         OR (stage='DELIVERED' AND NEW.event='CUSTOMER_ACCEPTED'))
  THEN RAISE EXCEPTION 'PRODUCTION_EVENT_OUT_OF_ORDER';
 END IF;
 IF (SELECT count(*) FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id=po.offer_id AND r.outcome='MATCHED')<>1
    OR NOT EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes r WHERE r.id=po.settlement_outcome_id AND r.outcome='MATCHED')
  THEN RAISE EXCEPTION 'PRODUCTION_SETTLEMENT_NOT_UNIQUE'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id=po.offer_id
           AND r.outcome NOT IN ('MATCHED','NOT_PAID')
           AND NOT (r.outcome='DUPLICATE' AND r.provider_payment_reference IS NOT DISTINCT FROM
                    (SELECT s.provider_payment_reference FROM commercial.custom_quote_receipt_outcomes s WHERE s.id=po.settlement_outcome_id)))
  THEN RAISE EXCEPTION 'PRODUCTION_PAYMENT_REVIEW_REQUIRED'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id=e.instruction_id
           WHERE i.offer_id=po.offer_id AND e.event='HELD_FOR_RECONCILIATION')
  THEN RAISE EXCEPTION 'PRODUCTION_PAYMENT_HELD'; END IF;
 IF NEW.event='DELIVERED' THEN
  SELECT e.artifact_sha256 INTO qa FROM commercial.custom_quote_production_events e
   WHERE e.order_id=NEW.order_id AND e.event='QA_PASSED' ORDER BY e.sequence DESC LIMIT 1;
  IF NEW.artifact_sha256 IS DISTINCT FROM qa THEN RAISE EXCEPTION 'PRODUCTION_DELIVERY_NOT_QA_ARTIFACT'; END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_production_events_check BEFORE INSERT ON commercial.custom_quote_production_events FOR EACH ROW EXECUTE FUNCTION commercial.check_production_event();

CREATE TRIGGER custom_quote_production_orders_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_production_orders FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_production_orders_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_production_orders FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_production_events_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_production_events FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_production_events_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_production_events FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();
