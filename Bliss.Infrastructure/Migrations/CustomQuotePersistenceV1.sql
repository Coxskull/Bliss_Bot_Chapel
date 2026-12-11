-- Issue #891 stage 2: persistence for individualized, country-native quotes (contract: Bliss.Domain.Commercial).
-- Append-only evidence. No price, floor, tier, currency conversion or provider object is created here, and
-- nothing reads or writes these tables until a later reviewed stage wires an endpoint.
-- Plain CREATE SCHEMA: the migration fails if "commercial" already exists, so every object in it at rollback
-- time that this file did not create is someone else's and is preserved (see CustomQuotePersistence.DownSql).
CREATE SCHEMA commercial;

CREATE FUNCTION commercial.reject_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN RAISE EXCEPTION 'commercial quote evidence is append-only'; END $$;

-- One issued offer per quote version: exact minor-unit amount, local currency and validity window.
CREATE TABLE commercial.custom_quote_offers(
 id uuid PRIMARY KEY,
 quote_id uuid NOT NULL,
 version_number integer NOT NULL CHECK(version_number>=1),
 -- Advertiser binding is enforced by the acceptance trigger and the membership-resolving endpoint (stage 3);
 -- no FK into the T02 provisioning contract tables.
 advertiser_id uuid NOT NULL,
 order_reference varchar(120) NOT NULL CHECK(length(btrim(order_reference))>0),
 market_country char(2) NOT NULL CHECK(market_country ~ '^[A-Z]{2}$'),
 market_profile_id uuid NOT NULL,
 currency_code char(3) NOT NULL CHECK(currency_code ~ '^[A-Z]{3}$'),
 subtotal_minor bigint NOT NULL CHECK(subtotal_minor>0),
 margin_basis_points integer NOT NULL CHECK(margin_basis_points BETWEEN 0 AND 10000),
 margin_minor bigint NOT NULL CHECK(margin_minor>=0),
 tax_jurisdiction varchar(40) NOT NULL CHECK(length(btrim(tax_jurisdiction))>0),
 tax_basis_points integer NOT NULL CHECK(tax_basis_points BETWEEN 0 AND 10000),
 tax_source_reference varchar(200) NOT NULL CHECK(length(btrim(tax_source_reference))>0),
 tax_minor bigint NOT NULL CHECK(tax_minor>=0),
 amount_minor bigint NOT NULL CHECK(amount_minor>0),
 cost_evidence jsonb NOT NULL CHECK(jsonb_typeof(cost_evidence)='array' AND jsonb_array_length(cost_evidence)>0),
 issued_at timestamptz NOT NULL CHECK(date_trunc('second',issued_at)=issued_at),
 expires_at timestamptz NOT NULL CHECK(date_trunc('second',expires_at)=expires_at),
 binding_digest char(64) NOT NULL CHECK(binding_digest ~ '^[0-9a-f]{64}$'),
 issued_by_subject varchar(200) NOT NULL CHECK(length(btrim(issued_by_subject))>0),
 approval_decision_id uuid NOT NULL,
 idempotency_key varchar(120) NOT NULL CHECK(length(btrim(idempotency_key))>0),
 recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(quote_id,version_number),
 UNIQUE(issued_by_subject,idempotency_key),
 UNIQUE(binding_digest),
 CHECK(amount_minor=subtotal_minor+margin_minor+tax_minor),
 CHECK(expires_at>issued_at AND expires_at<=issued_at+interval '30 days')
);
-- Issue and acceptance of the same quote are serialized on one transaction-scoped lock per quote, taken by the
-- database itself, so no endpoint can race a new version past an acceptance. Each statement in these plpgsql
-- functions reads a fresh snapshot after the lock under READ COMMITTED (the default; callers must not raise it).
CREATE FUNCTION commercial.lock_quote(q uuid) RETURNS void LANGUAGE sql AS $$ SELECT pg_advisory_xact_lock(891, hashtext(q::text)) $$;
CREATE FUNCTION commercial.check_offer_issue() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE prev commercial.custom_quote_offers%ROWTYPE;
BEGIN
 PERFORM commercial.lock_quote(NEW.quote_id);
 SELECT * INTO prev FROM commercial.custom_quote_offers WHERE quote_id=NEW.quote_id ORDER BY version_number DESC LIMIT 1;
 IF NEW.version_number<>coalesce(prev.version_number,0)+1 THEN RAISE EXCEPTION 'QUOTE_VERSION_NOT_SEQUENTIAL'; END IF;
 IF prev.id IS NOT NULL AND prev.advertiser_id<>NEW.advertiser_id THEN RAISE EXCEPTION 'QUOTE_ADVERTISER_CHANGED'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_acceptances a JOIN commercial.custom_quote_offers x ON x.id=a.offer_id
           WHERE x.quote_id=NEW.quote_id) THEN RAISE EXCEPTION 'QUOTE_ALREADY_ACCEPTED'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_offers_issue_check BEFORE INSERT ON commercial.custom_quote_offers FOR EACH ROW EXECUTE FUNCTION commercial.check_offer_issue();
CREATE INDEX custom_quote_offers_by_advertiser ON commercial.custom_quote_offers(advertiser_id,issued_at,id);
CREATE TRIGGER custom_quote_offers_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_offers FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_offers_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_offers FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();

-- At most one acceptance per offer, by the offer's own advertiser, with the exact binding digest, before expiry,
-- and only for the latest issued version of the quote.
CREATE TABLE commercial.custom_quote_acceptances(
 offer_id uuid PRIMARY KEY REFERENCES commercial.custom_quote_offers(id),
 advertiser_id uuid NOT NULL,
 accepted_by_subject varchar(200) NOT NULL CHECK(length(btrim(accepted_by_subject))>0),
 presented_digest char(64) NOT NULL CHECK(presented_digest ~ '^[0-9a-f]{64}$'),
 idempotency_key varchar(120) NOT NULL CHECK(length(btrim(idempotency_key))>0),
 accepted_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE FUNCTION commercial.check_acceptance() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE o commercial.custom_quote_offers%ROWTYPE;
BEGIN
 SELECT * INTO o FROM commercial.custom_quote_offers WHERE id=NEW.offer_id;
 IF o.id IS NOT NULL THEN PERFORM commercial.lock_quote(o.quote_id); END IF;
 IF NEW.advertiser_id<>o.advertiser_id THEN RAISE EXCEPTION 'QUOTE_ACCEPTANCE_WRONG_CUSTOMER'; END IF;
 IF NEW.presented_digest<>o.binding_digest THEN RAISE EXCEPTION 'QUOTE_ACCEPTANCE_TAMPERED'; END IF;
 IF NEW.accepted_at>=o.expires_at OR NEW.accepted_at<o.issued_at THEN RAISE EXCEPTION 'QUOTE_ACCEPTANCE_OUTSIDE_VALIDITY'; END IF;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_offers x WHERE x.quote_id=o.quote_id AND x.version_number>o.version_number)
  THEN RAISE EXCEPTION 'QUOTE_ACCEPTANCE_NOT_CURRENT_VERSION'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_acceptances_check BEFORE INSERT ON commercial.custom_quote_acceptances FOR EACH ROW EXECUTE FUNCTION commercial.check_acceptance();
CREATE TRIGGER custom_quote_acceptances_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_acceptances FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_acceptances_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_acceptances FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();

-- Every provider observation examined against an accepted offer, with its matcher outcome. Observations are
-- append-only and keyed by their own id: an asynchronous payment can be observed NOT_PAID (a hold) and later
-- MATCHED as a new observation, never by rewriting the earlier one. Each provider event is recorded once; at most
-- one MATCHED settlement exists per offer, per provider payment and per provider receipt.
CREATE TABLE commercial.custom_quote_receipt_outcomes(
 id uuid PRIMARY KEY,
 offer_id uuid NOT NULL REFERENCES commercial.custom_quote_acceptances(offer_id),
 provider varchar(40) NOT NULL CHECK(provider ~ '^[A-Z][A-Z0-9_]{1,39}$'),
 provider_event_id varchar(255) NOT NULL CHECK(length(btrim(provider_event_id))>0),
 receipt_id varchar(255) NOT NULL CHECK(length(btrim(receipt_id))>0),
 outcome varchar(40) NOT NULL CHECK(outcome IN ('MATCHED','NOT_PAID','TEST_MODE','QUOTE_MISMATCH','PAYMENT_REFERENCE_MISMATCH',
  'DIGEST_MISMATCH','AMOUNT_MISMATCH','CURRENCY_MISMATCH','PAID_AT_MISSING','PAID_BEFORE_ACCEPTANCE','PAID_AFTER_EXPIRY','DUPLICATE')),
 provider_payment_reference varchar(255) CHECK(provider_payment_reference IS NULL OR length(btrim(provider_payment_reference))>0),
 amount_minor bigint NOT NULL,
 currency_code char(3) NOT NULL CHECK(currency_code ~ '^[A-Z]{3}$'),
 provider_paid_at timestamptz,
 live_mode boolean NOT NULL,
 observed_at timestamptz NOT NULL,
 recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 UNIQUE(provider,provider_event_id),
 CHECK(outcome<>'MATCHED' OR (provider_paid_at IS NOT NULL AND provider_payment_reference IS NOT NULL AND live_mode))
);
CREATE INDEX custom_quote_receipt_outcomes_by_offer ON commercial.custom_quote_receipt_outcomes(offer_id,observed_at,id);
CREATE UNIQUE INDEX custom_quote_one_settlement_per_payment ON commercial.custom_quote_receipt_outcomes(provider,provider_payment_reference) WHERE outcome='MATCHED';
CREATE UNIQUE INDEX custom_quote_one_settlement_per_receipt ON commercial.custom_quote_receipt_outcomes(provider,receipt_id) WHERE outcome='MATCHED';
CREATE UNIQUE INDEX custom_quote_one_settlement_per_offer ON commercial.custom_quote_receipt_outcomes(offer_id) WHERE outcome='MATCHED';
CREATE FUNCTION commercial.check_settlement() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE o commercial.custom_quote_offers%ROWTYPE; a commercial.custom_quote_acceptances%ROWTYPE;
BEGIN
 IF NEW.outcome<>'MATCHED' THEN RETURN NEW; END IF;
 SELECT * INTO o FROM commercial.custom_quote_offers WHERE id=NEW.offer_id;
 SELECT * INTO a FROM commercial.custom_quote_acceptances WHERE offer_id=NEW.offer_id;
 IF NEW.amount_minor<>o.amount_minor OR NEW.currency_code<>o.currency_code
    OR NEW.provider_paid_at<a.accepted_at OR NEW.provider_paid_at>=o.expires_at
  THEN RAISE EXCEPTION 'QUOTE_SETTLEMENT_NOT_EXACT'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER custom_quote_receipt_outcomes_check BEFORE INSERT ON commercial.custom_quote_receipt_outcomes FOR EACH ROW EXECUTE FUNCTION commercial.check_settlement();
CREATE TRIGGER custom_quote_receipt_outcomes_no_mutation BEFORE UPDATE OR DELETE ON commercial.custom_quote_receipt_outcomes FOR EACH ROW EXECUTE FUNCTION commercial.reject_mutation();
CREATE TRIGGER custom_quote_receipt_outcomes_no_truncate BEFORE TRUNCATE ON commercial.custom_quote_receipt_outcomes FOR EACH STATEMENT EXECUTE FUNCTION commercial.reject_mutation();

-- Reporting is per currency only; there is deliberately no cross-currency total.
CREATE VIEW commercial.custom_quote_settled_by_currency AS
 SELECT o.currency_code, count(*) AS settled_orders, sum(o.amount_minor) AS settled_amount_minor
 FROM commercial.custom_quote_receipt_outcomes r JOIN commercial.custom_quote_offers o ON o.id=r.offer_id
 WHERE r.outcome='MATCHED' GROUP BY o.currency_code;
