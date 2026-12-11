using System.Reflection;
using Bliss.Infrastructure.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Bliss.Tests.Domain;

// Issue #891 stage 2. The SQL itself is applied for real by CI's PostgreSQL 16/18 migration rehearsal jobs.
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
    public void Migration_is_registered_after_existing_migrations_and_cannot_be_dropped_automatically()
    {
        var id = typeof(CustomQuotePersistence).GetCustomAttribute<MigrationAttribute>()!.Id;
        Assert.Equal("20261211060000_CustomQuotePersistence", id);
        var others = typeof(CustomQuotePersistence).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id).Where(x => x is not null && x != id).ToArray();
        Assert.All(others, other => Assert.True(string.CompareOrdinal(other, id) < 0, other + " must precede the quote migration"));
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
    }
}
