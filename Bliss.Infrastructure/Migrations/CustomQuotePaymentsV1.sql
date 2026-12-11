-- Issue #891 stage 5: append-only payment instructions, provider bindings and attempt lifecycle for accepted custom
-- quotes, plus a scoped revision of commercial.check_settlement. Additive to schema "commercial" (stage 2); existing
-- offers, acceptances and observations are untouched. No provider object, amount or currency is created here.

-- One row per provider attempt for one accepted offer, written BEFORE any provider request. request_snapshot is the
-- complete canonical provider request; a retry of the same attempt re-sends it byte-for-byte.
CREATE TABLE commercial.custom_quote_payment_instructions(
 id uuid PRIMARY KEY,
 offer_id uuid NOT NULL REFERENCES commercial.custom_quote_acceptances(offer_id),
 attempt integer NOT NULL CHECK(attempt BETWEEN 1 AND 5),
 provider varchar(40) NOT NULL CHECK(provider ~ '^[A-Z][A-Z0-9_]{1,39}$'),
 provider_idempotency_key varchar(120) NOT NULL CHECK(provider_idempotency_key ~ '^alpha-cq-[0-9a-f]{32}-a[1-5]$'),
 provider_amount bigint NOT NULL CHECK(provider_amount > 0),
 provider_currency char(3) NOT NULL CHECK(provider_currency ~ '^[a-z]{3}$'),
 session_expires_at timestamptz NOT NULL CHECK(date_trunc('second', session_expires_at) = session_expires_at),
 request_snapshot text NOT NULL CHECK(length(request_snapshot) BETWEEN 2 AND 8000),
 request_sha256 char(64) NOT NULL CHECK(request_sha256 ~ '^[0-9a-f]{64}$'),
 prepared_by varchar(200) NOT NULL CHECK(length(btrim(prepared_by)) > 0),
 prepared_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(offer_id, attempt),
 UNIQUE(provider, provider_idempotency_key),
 CHECK(request_sha256 = encode(sha256(convert_to(request_snapshot, 'UTF8')), 'hex')),
 CHECK(session_expires_at >= prepared_at + interval '30 minutes' AND session_expires_at <= prepared_at + interval '24 hours')
);

-- The provider's Checkout Session identity for an instruction, recorded BEFORE any customer receives a link.
CREATE TABLE commercial.custom_quote_payment_bindings(
 instruction_id uuid PRIMARY KEY REFERENCES commercial.custom_quote_payment_instructions(id),
 provider varchar(40) NOT NULL,
 checkout_session_id varchar(255) NOT NULL CHECK(length(btrim(checkout_session_id)) > 0),
 recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(provider, checkout_session_id)
);

-- Attempt lifecycle evidence, append-only. PAYMENT_LINKED carries the verified PaymentIntent identity, which is
-- distinct from the Checkout Session identity and unique per provider.
CREATE TABLE commercial.custom_quote_payment_events(
 id uuid PRIMARY KEY,
 instruction_id uuid NOT NULL REFERENCES commercial.custom_quote_payment_instructions(id),
 provider varchar(40) NOT NULL,
 provider_event_id varchar(255) NOT NULL CHECK(length(btrim(provider_event_id)) > 0),
 event varchar(40) NOT NULL CHECK(event IN ('CREATION_FAILED_CONFIRMED','SESSION_EXPIRED_UNPAID','PAYMENT_PENDING','PAYMENT_LINKED',
  'HELD_FOR_RECONCILIATION')),
 payment_intent_id varchar(255) CHECK(payment_intent_id IS NULL OR length(btrim(payment_intent_id)) > 0),
 observed_at timestamptz NOT NULL,
 recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(provider, provider_event_id),
 CHECK((event = 'PAYMENT_LINKED') = (payment_intent_id IS NOT NULL))
);
CREATE UNIQUE INDEX custom_quote_one_payment_link_per_intent ON commercial.custom_quote_payment_events(provider, payment_intent_id)
 WHERE event = 'PAYMENT_LINKED';
CREATE UNIQUE INDEX custom_quote_one_payment_link_per_instruction ON commercial.custom_quote_payment_events(instruction_id)
 WHERE event = 'PAYMENT_LINKED';

-- Instruction invariants, serialized per quote under the stage 2 lock: the offer is the current accepted version and
-- unexpired; currency and expiry derive from it; attempts are sequential; a new attempt requires the previous one to
-- have terminal unpaid evidence and no payment linkage anywhere on the offer.
CREATE FUNCTION commercial.check_payment_instruction() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE o commercial.custom_quote_offers%ROWTYPE; prev commercial.custom_quote_payment_instructions%ROWTYPE;
BEGIN
 SELECT * INTO o FROM commercial.custom_quote_offers WHERE id = NEW.offer_id;
 IF o.id IS NULL THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_OFFER_REQUIRED'; END IF;
 PERFORM commercial.lock_quote(o.quote_id);
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_offers x WHERE x.quote_id = o.quote_id AND x.version_number > o.version_number)
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_NOT_CURRENT_VERSION'; END IF;
 IF NEW.prepared_at >= o.expires_at OR NEW.session_expires_at > o.expires_at THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_OUTSIDE_VALIDITY'; END IF;
 IF NEW.provider_currency <> lower(o.currency_code) THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_CURRENCY_MISMATCH'; END IF;
 IF position(o.id::text IN NEW.request_snapshot) = 0 OR position(o.binding_digest IN NEW.request_snapshot) = 0
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_SNAPSHOT_NOT_BOUND'; END IF;
 IF NEW.provider_idempotency_key <> 'alpha-cq-' || replace(o.id::text, '-', '') || '-a' || NEW.attempt
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_KEY_MISMATCH'; END IF;
 SELECT * INTO prev FROM commercial.custom_quote_payment_instructions WHERE offer_id = NEW.offer_id ORDER BY attempt DESC LIMIT 1;
 IF NEW.attempt <> coalesce(prev.attempt, 0) + 1 THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_ATTEMPT_NOT_SEQUENTIAL'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e JOIN commercial.custom_quote_payment_instructions i ON i.id = e.instruction_id
           WHERE i.offer_id = NEW.offer_id AND e.event IN ('PAYMENT_LINKED','PAYMENT_PENDING','HELD_FOR_RECONCILIATION'))
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_PAYMENT_IN_PROGRESS'; END IF;
 IF prev.id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e
           WHERE e.instruction_id = prev.id AND e.event IN ('CREATION_FAILED_CONFIRMED','SESSION_EXPIRED_UNPAID'))
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_PREVIOUS_NOT_TERMINAL'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes r WHERE r.offer_id = NEW.offer_id AND r.outcome = 'MATCHED')
  THEN RAISE EXCEPTION 'PAYMENT_INSTRUCTION_ALREADY_SETTLED'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_payment_instructions_check BEFORE INSERT ON commercial.custom_quote_payment_instructions
 FOR EACH ROW EXECUTE FUNCTION commercial.check_payment_instruction();

CREATE FUNCTION commercial.check_payment_binding() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE i commercial.custom_quote_payment_instructions%ROWTYPE;
BEGIN
 SELECT * INTO i FROM commercial.custom_quote_payment_instructions WHERE id = NEW.instruction_id;
 IF i.id IS NULL OR i.provider <> NEW.provider THEN RAISE EXCEPTION 'PAYMENT_BINDING_PROVIDER_MISMATCH'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e WHERE e.instruction_id = i.id
           AND e.event IN ('CREATION_FAILED_CONFIRMED','HELD_FOR_RECONCILIATION'))
  THEN RAISE EXCEPTION 'PAYMENT_BINDING_ATTEMPT_CLOSED'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_payment_bindings_check BEFORE INSERT ON commercial.custom_quote_payment_bindings
 FOR EACH ROW EXECUTE FUNCTION commercial.check_payment_binding();

-- Lifecycle: only for this instruction's provider; session and payment events need a recorded binding; a confirmed
-- creation failure needs no binding; nothing follows a payment linkage except holds; expiry never follows a linkage.
CREATE FUNCTION commercial.check_payment_event() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE i commercial.custom_quote_payment_instructions%ROWTYPE; bound boolean;
BEGIN
 SELECT * INTO i FROM commercial.custom_quote_payment_instructions WHERE id = NEW.instruction_id;
 IF i.id IS NULL OR i.provider <> NEW.provider THEN RAISE EXCEPTION 'PAYMENT_EVENT_PROVIDER_MISMATCH'; END IF;
 bound := EXISTS(SELECT 1 FROM commercial.custom_quote_payment_bindings b WHERE b.instruction_id = i.id);
 IF NEW.event = 'CREATION_FAILED_CONFIRMED' AND bound THEN RAISE EXCEPTION 'PAYMENT_EVENT_CREATION_ALREADY_BOUND'; END IF;
 IF NEW.event IN ('SESSION_EXPIRED_UNPAID','PAYMENT_PENDING','PAYMENT_LINKED') AND NOT bound THEN RAISE EXCEPTION 'PAYMENT_EVENT_BINDING_REQUIRED'; END IF;
 IF NEW.event = 'SESSION_EXPIRED_UNPAID' AND EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events e
           WHERE e.instruction_id = i.id AND e.event IN ('PAYMENT_LINKED','PAYMENT_PENDING'))
  THEN RAISE EXCEPTION 'PAYMENT_EVENT_EXPIRY_AFTER_PAYMENT'; END IF;
 IF NEW.observed_at < i.prepared_at THEN RAISE EXCEPTION 'PAYMENT_EVENT_BEFORE_INSTRUCTION'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_payment_events_check BEFORE INSERT ON commercial.custom_quote_payment_events
 FOR EACH ROW EXECUTE FUNCTION commercial.check_payment_event();

CREATE TRIGGER custom_quote_payment_instructions_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_payment_instructions FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_payment_instructions_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_payment_instructions FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_payment_bindings_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_payment_bindings FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_payment_bindings_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_payment_bindings FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_payment_events_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_payment_events FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_payment_events_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_payment_events FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();

-- Scoped settlement revision: in addition to the stage 2 exact amount/currency/window checks, a MATCHED observation
-- must name a Checkout Session recorded in advance for an instruction of THIS offer (receipt_id), and the PaymentIntent
-- verified and linked to that same instruction (provider_payment_reference). Webhook metadata or a return URL alone
-- can never settle. Non-MATCHED observations are unchanged.
CREATE OR REPLACE FUNCTION commercial.check_settlement() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE o commercial.custom_quote_offers%ROWTYPE; a commercial.custom_quote_acceptances%ROWTYPE;
BEGIN
 IF NEW.outcome<>'MATCHED' THEN RETURN NEW; END IF;
 SELECT * INTO o FROM commercial.custom_quote_offers WHERE id=NEW.offer_id;
 SELECT * INTO a FROM commercial.custom_quote_acceptances WHERE offer_id=NEW.offer_id;
 IF NEW.amount_minor<>o.amount_minor OR NEW.currency_code<>o.currency_code
    OR NEW.provider_paid_at<a.accepted_at OR NEW.provider_paid_at>=o.expires_at
  THEN RAISE EXCEPTION 'QUOTE_SETTLEMENT_NOT_EXACT'; END IF;
 IF NOT EXISTS(SELECT 1 FROM commercial.custom_quote_payment_instructions i
           JOIN commercial.custom_quote_payment_bindings b ON b.instruction_id = i.id
           JOIN commercial.custom_quote_payment_events e ON e.instruction_id = i.id AND e.event = 'PAYMENT_LINKED'
           WHERE i.offer_id = NEW.offer_id AND i.provider = NEW.provider AND b.checkout_session_id = NEW.receipt_id
             AND e.payment_intent_id = NEW.provider_payment_reference)
  THEN RAISE EXCEPTION 'QUOTE_SETTLEMENT_NOT_PRE_RECORDED'; END IF;
 RETURN NEW;
END $$;
