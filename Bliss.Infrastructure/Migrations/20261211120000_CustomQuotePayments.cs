using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Bliss.Infrastructure.Migrations;
// Issue #891 stage 5: append-only payment instructions, provider bindings and attempt lifecycle, plus a scoped
// settlement check (schema "commercial"). Additive; nothing calls a provider. Production application only through
// the guarded targeted runner with a fresh recovery receipt and explicit authorization.
[DbContext(typeof(BlissDbContext))]
[Migration("20261211120000_CustomQuotePayments")]
public sealed partial class CustomQuotePayments:Migration
{
 public static string UpSql
 {
  get
  {
   using var stream=typeof(CustomQuotePayments).Assembly.GetManifestResourceStream("Bliss.CustomQuotePaymentsV1.sql")??throw new InvalidOperationException("Custom quote payments migration resource missing.");
   using var reader=new StreamReader(stream);return reader.ReadToEnd();
  }
 }
 // Reversible only while no payment evidence exists: locks the three new tables first, refuses if any row exists,
 // restores the stage 2 settlement check verbatim, then drops exactly this migration's objects without CASCADE.
 public const string DownSql = """
DO $down$ BEGIN
 LOCK TABLE commercial.custom_quote_payment_instructions, commercial.custom_quote_payment_bindings, commercial.custom_quote_payment_events
  IN ACCESS EXCLUSIVE MODE;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_payment_instructions) OR EXISTS(SELECT 1 FROM commercial.custom_quote_payment_bindings)
    OR EXISTS(SELECT 1 FROM commercial.custom_quote_payment_events)
 THEN RAISE EXCEPTION 'commercial payment evidence exists; reviewed remediation is required'; END IF;
 -- One statement: a refusal above can never be followed by any change below.
 EXECUTE $f$
CREATE OR REPLACE FUNCTION commercial.check_settlement() RETURNS trigger LANGUAGE plpgsql AS $$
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
 $f$;
 DROP TABLE commercial.custom_quote_payment_events;
 DROP TABLE commercial.custom_quote_payment_bindings;
 DROP TABLE commercial.custom_quote_payment_instructions;
 DROP FUNCTION commercial.check_payment_event();
 DROP FUNCTION commercial.check_payment_binding();
 DROP FUNCTION commercial.check_payment_instruction();
END $down$;
""";
 protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(UpSql);
 protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(DownSql);
}
