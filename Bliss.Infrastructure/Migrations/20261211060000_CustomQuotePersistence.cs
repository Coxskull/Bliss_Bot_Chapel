using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Bliss.Infrastructure.Migrations;
// Issue #891 stage 2: append-only persistence for individualized country-native quote offers, acceptances and
// provider receipt outcomes (schema "commercial"). No endpoint reads or writes it until a later reviewed stage.
[DbContext(typeof(BlissDbContext))]
[Migration("20261211060000_CustomQuotePersistence")]
public sealed partial class CustomQuotePersistence:Migration
{
 public static string UpSql
 {
  get
  {
   using var stream=typeof(CustomQuotePersistence).Assembly.GetManifestResourceStream("Bliss.CustomQuotePersistenceV1.sql")??throw new InvalidOperationException("Custom quote persistence migration resource missing.");
   using var reader=new StreamReader(stream);return reader.ReadToEnd();
  }
 }
 // Reversible only while no evidence exists. Drops exactly the objects UpSql created, in dependency order and
 // without CASCADE: an unrelated object that depends on one of them makes the whole rollback fail (nothing is
 // dropped), and the schema itself is dropped only if it is then empty, so unrelated objects in it are kept.
 public const string DownSql = """
DO $$ BEGIN
 -- Exclude every writer first (held to the end of the transaction), so no evidence can be committed between the
 -- emptiness check and the drops. A concurrent uncommitted insert makes this wait, then the check sees its row.
 LOCK TABLE commercial.custom_quote_offers, commercial.custom_quote_acceptances, commercial.custom_quote_receipt_outcomes
  IN ACCESS EXCLUSIVE MODE;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_offers) OR EXISTS(SELECT 1 FROM commercial.custom_quote_acceptances)
    OR EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes)
 THEN RAISE EXCEPTION 'commercial quote evidence exists; reviewed remediation is required'; END IF;
 DROP VIEW commercial.custom_quote_settled_by_currency;
 DROP TABLE commercial.custom_quote_receipt_outcomes;
 DROP TABLE commercial.custom_quote_acceptances;
 DROP TABLE commercial.custom_quote_offers;
 DROP FUNCTION commercial.check_settlement();
 DROP FUNCTION commercial.check_acceptance();
 DROP FUNCTION commercial.check_offer_issue();
 DROP FUNCTION commercial.lock_quote(uuid);
 DROP FUNCTION commercial.reject_mutation();
 BEGIN DROP SCHEMA commercial;
 EXCEPTION WHEN dependent_objects_still_exist THEN RAISE NOTICE 'schema commercial kept: it holds objects this migration did not create';
 END;
END $$;
""";
 protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(UpSql);
 protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(DownSql);
}
