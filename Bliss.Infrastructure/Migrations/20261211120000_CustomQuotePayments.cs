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
 // PostgreSQL 18 also records NOT NULL as pg_constraint rows (contype 'n'); those are excluded because nullability is
 // already pinned by each COL line (attnotnull), so the reviewed definition is identical on PostgreSQL 16 and 18.
 // The reviewed catalog definition of the installed objects (columns, constraints, indexes, trigger bindings), one line per
 // definition in the exact form produced by CatalogQuery; the guarded runner refuses any installed state that differs.
 public static string[] CatalogDefinition
 {
  get
  {
   using var stream=typeof(CustomQuotePayments).Assembly.GetManifestResourceStream("Bliss.CustomQuotePaymentsV1.catalog.txt")??throw new InvalidOperationException("Custom quote payments catalog resource missing.");
   using var reader=new StreamReader(stream);
   return reader.ReadToEnd().Split('\n').Select(x=>x.TrimEnd('\r')).Where(x=>x.Length>0).ToArray();
  }
 }
 public const string CatalogQuery = """
WITH n AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'commercial'),
t AS (SELECT c.oid, c.relname FROM pg_catalog.pg_class c, n WHERE c.relnamespace = n.oid AND c.relkind = 'r' AND c.relname = ANY(ARRAY['custom_quote_payment_instructions','custom_quote_payment_bindings','custom_quote_payment_events']))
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
 // Function bodies exactly as written in the migration SQL (pg_proc.prosrc is the text between the $$ quotes).
 public static IReadOnlyDictionary<string,string> FunctionBodies(string sql)=>
  System.Text.RegularExpressions.Regex.Matches(sql,@"CREATE (?:OR REPLACE )?FUNCTION commercial\.(\w+)\([^)]*\)[^$]*?AS \$\$(.*?)\$\$;",System.Text.RegularExpressions.RegexOptions.Singleline)
   .ToDictionary(m=>m.Groups[1].Value,m=>m.Groups[2].Value);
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
