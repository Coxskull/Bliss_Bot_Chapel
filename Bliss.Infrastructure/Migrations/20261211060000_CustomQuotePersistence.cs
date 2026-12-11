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
 // Reversible only while no evidence exists; once any offer, acceptance or receipt outcome is recorded, the
 // rollback refuses and reviewed remediation is required.
 public const string DownSql = """
DO $$ BEGIN
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_offers) OR EXISTS(SELECT 1 FROM commercial.custom_quote_acceptances)
    OR EXISTS(SELECT 1 FROM commercial.custom_quote_receipt_outcomes)
 THEN RAISE EXCEPTION 'commercial quote evidence exists; reviewed remediation is required'; END IF;
 -- Inside the same statement as the check, so the drop can never run after a refusal.
 EXECUTE 'DROP SCHEMA commercial CASCADE';
END $$;
""";
 protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(UpSql);
 protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(DownSql);
}
