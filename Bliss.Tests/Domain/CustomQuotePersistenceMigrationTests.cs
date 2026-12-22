using System.Reflection;
using Bliss.Infrastructure.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Tests.Domain;

// Issue #891 stage 2. Behaviour is exercised on real PostgreSQL by CustomQuotePersistencePostgresTests and the
// PostgreSQL 16/18 migration rehearsal jobs; these checks pin the reviewed shape of the SQL text.
public sealed class CustomQuotePersistenceMigrationTests
{
    private static string Sql()
    {
        using var s = typeof(CustomQuotePersistence).Assembly.GetManifestResourceStream("Bliss.CustomQuotePersistenceV1.sql");
        Assert.NotNull(s);
        using var r = new StreamReader(s!);
        return r.ReadToEnd();
    }

    [Fact]
    public void Migration_is_registered_after_existing_migrations()
    {
        var id = typeof(CustomQuotePersistence).GetCustomAttribute<MigrationAttribute>()!.Id;
        Assert.Equal("20261211060000_CustomQuotePersistence", id);
        var others = typeof(CustomQuotePersistence).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id).Where(x => x is not null && x != id).ToArray();
        // Only the stage 5 payments and stage 7 production steps (which depend on it) follow the stage 2 migration.
        Assert.All(others.Where(x => x is not ("20261211120000_CustomQuotePayments" or "20261212030000_CustomQuoteProduction")),
            other => Assert.True(string.CompareOrdinal(other, id) < 0, other + " must precede the quote migration"));
        Assert.True(string.CompareOrdinal(id, "20261211120000_CustomQuotePayments") < 0);
        Assert.True(string.CompareOrdinal("20261211120000_CustomQuotePayments", "20261212030000_CustomQuoteProduction") < 0);
    }

    [Fact]
    public void Schema_is_append_only_and_enforces_exact_amounts_without_any_price_literal()
    {
        var sql = Sql();
        foreach (var table in new[] { "custom_quote_offers", "custom_quote_acceptances", "custom_quote_receipt_outcomes" })
        {
            Assert.Contains($"CREATE TRIGGER {table}_no_mutation BEFORE UPDATE OR DELETE", sql);
            Assert.Contains($"CREATE TRIGGER {table}_no_truncate BEFORE TRUNCATE", sql);
        }
        Assert.Contains("CHECK(amount_minor=subtotal_minor+margin_minor+tax_minor)", sql);
        Assert.Contains("CHECK(date_trunc('second',issued_at)=issued_at)", sql);
        Assert.Contains("custom_quote_one_settlement_per_offer", sql);
        Assert.Contains("QUOTE_ACCEPTANCE_NOT_CURRENT_VERSION", sql);
        Assert.Contains("QUOTE_SETTLEMENT_NOT_EXACT", sql);
        // No fixed price, minimum, tier or conversion is encoded in the schema.
        Assert.DoesNotContain("14900", sql);
        Assert.DoesNotContain("exchange", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("minimum", sql, StringComparison.OrdinalIgnoreCase);
        // Reporting is per currency; no cross-currency total.
        Assert.Contains("GROUP BY o.currency_code", sql);
        // Issue and acceptance share one per-quote transaction lock; receipts are append-only observations with a
        // unique provider event and at most one settlement per offer, provider payment and provider receipt.
        Assert.Contains("pg_advisory_xact_lock", sql);
        Assert.Contains("UNIQUE(provider,provider_event_id)", sql);
        Assert.Contains("custom_quote_one_settlement_per_payment", sql);
        Assert.Contains("custom_quote_one_settlement_per_receipt", sql);
    }

    [Fact]
    public void Schema_is_created_exclusively_and_rollback_drops_only_owned_objects_without_cascade()
    {
        var sql = Sql();
        Assert.Contains("CREATE SCHEMA commercial;", sql);
        Assert.DoesNotContain("IF NOT EXISTS", sql);
        var down = CustomQuotePersistence.DownSql;
        Assert.DoesNotContain("CASCADE", down, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reviewed remediation is required", down);
        // Every object the migration creates is dropped by name, children before parents.
        foreach (var created in System.Text.RegularExpressions.Regex.Matches(sql, @"CREATE (?:FUNCTION|TABLE|VIEW) (commercial\.\w+)").Select(m => m.Groups[1].Value))
            Assert.Contains(created, down);
        Assert.True(down.IndexOf("DROP TABLE commercial.custom_quote_receipt_outcomes", StringComparison.Ordinal)
            < down.IndexOf("DROP TABLE commercial.custom_quote_acceptances", StringComparison.Ordinal));
        Assert.True(down.IndexOf("DROP TABLE commercial.custom_quote_acceptances", StringComparison.Ordinal)
            < down.IndexOf("DROP TABLE commercial.custom_quote_offers", StringComparison.Ordinal));
        Assert.Contains("WHEN dependent_objects_still_exist", down);
    }
}
