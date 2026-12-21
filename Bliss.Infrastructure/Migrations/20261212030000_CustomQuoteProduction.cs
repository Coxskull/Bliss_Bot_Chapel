using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Bliss.Infrastructure.Migrations;
// Issue #891 stage 7: custom-quote production orders (opened only on one verified MATCHED settlement with no held or
// contradicting payment evidence, bound to the offer's stored terms) and their append-only production lifecycle
// (schema "commercial"). Requires stages 2 and 5. Additive; nothing manufactures, delivers, charges or contacts
// anyone. Production application only through the guarded targeted runner with explicit authorization.
[DbContext(typeof(BlissDbContext))]
[Migration("20261212030000_CustomQuoteProduction")]
public sealed partial class CustomQuoteProduction:Migration
{
 public static string UpSql
 {
  get
  {
   using var stream=typeof(CustomQuoteProduction).Assembly.GetManifestResourceStream("Bliss.CustomQuoteProductionV1.sql")??throw new InvalidOperationException("Custom quote production migration resource missing.");
   using var reader=new StreamReader(stream);return reader.ReadToEnd();
  }
 }
 // The reviewed catalog definition of the installed objects (columns, constraints except PostgreSQL 18 NOT NULL rows,
 // indexes, trigger bindings), one line per definition in the exact form produced by CatalogQuery.
 public static string[] CatalogDefinition
 {
  get
  {
   using var stream=typeof(CustomQuoteProduction).Assembly.GetManifestResourceStream("Bliss.CustomQuoteProductionV1.catalog.txt")??throw new InvalidOperationException("Custom quote production catalog resource missing.");
   using var reader=new StreamReader(stream);
   return reader.ReadToEnd().Split('\n').Select(x=>x.TrimEnd('\r')).Where(x=>x.Length>0).ToArray();
  }
 }
 public const string CatalogQuery = """
WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial'),
t AS (SELECT c.oid, c.relname FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'r' AND c.relname = ANY(ARRAY['custom_quote_production_orders','custom_quote_production_events']))
SELECT line FROM (
 SELECT 'COL|' || t.relname || '|' || a.attname || '|' || pg_catalog.format_type(a.atttypid, a.atttypmod) || '|' || a.attnotnull::text || '|'
        || coalesce(pg_catalog.pg_get_expr(d.adbin, d.adrelid), '') AS line
 FROM t JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
 LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
 UNION ALL
 SELECT 'CON|' || t.relname || '|' || k.contype::text || '|' || pg_catalog.pg_get_constraintdef(k.oid) FROM t JOIN pg_catalog.pg_constraint k ON k.conrelid = t.oid AND k.contype <> 'n'
 UNION ALL
 SELECT 'IDX|' || pg_catalog.pg_get_indexdef(i.indexrelid) FROM t JOIN pg_catalog.pg_index i ON i.indrelid = t.oid
 UNION ALL
 SELECT 'TRG|' || t.relname || '|' || g.tgname || '|' || p.proname || '|' || g.tgtype::text || '|' || g.tgenabled::text
 FROM t JOIN pg_catalog.pg_trigger g ON g.tgrelid = t.oid AND NOT g.tgisinternal JOIN pg_catalog.pg_proc p ON p.oid = g.tgfoid
) x ORDER BY line COLLATE "C"
""";
 // Reversible only while no production evidence exists: locks both tables first, refuses if any row exists, then drops
 // exactly this migration's objects without CASCADE, in one statement (a refusal can never be followed by a change).
 public const string DownSql = """
DO $down$ BEGIN
 LOCK TABLE commercial.custom_quote_production_orders, commercial.custom_quote_production_events IN ACCESS EXCLUSIVE MODE;
 IF EXISTS(SELECT 1 FROM commercial.custom_quote_production_orders) OR EXISTS(SELECT 1 FROM commercial.custom_quote_production_events)
 THEN RAISE EXCEPTION 'commercial production evidence exists; reviewed remediation is required'; END IF;
 DROP TABLE commercial.custom_quote_production_events;
 DROP TABLE commercial.custom_quote_production_orders;
 DROP FUNCTION commercial.check_production_event();
 DROP FUNCTION commercial.check_production_order();
END $down$;
""";
 protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(UpSql);
 protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql(DownSql);
}
