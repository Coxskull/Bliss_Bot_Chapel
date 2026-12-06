using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Domain.Entities;
using Bliss.Domain.Rules;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-019 Task 7: the reviewed SQL that establishes the single canonical match rule in Bliss production.
public sealed class CanonicalMatchRuleSqlTests
{
    private static string Sql()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "docs", "sql", "agm-019-t07-canonical-match-rule.sql"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, "docs", "sql", "agm-019-t07-canonical-match-rule.sql"));
    }

    private static string Statements() => string.Join("\n", Sql().Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));

    [Fact]
    public void Sql_carries_exactly_the_canonical_phase_2_document_and_only_a_guarded_insert()
    {
        var sql = Sql();
        var document = Regex.Match(sql, @"\$rule\$(.*?)\$rule\$", RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal(Phase2DataSeeder.RuleDocumentJson.ReplaceLineEndings("\n"), document);
        var parsed = DeterministicRuleEvaluator.ParseDocument(document);
        var canonical = DeterministicRuleEvaluator.ParseDocument(Phase2DataSeeder.RuleDocumentJson);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(canonical), System.Text.Json.JsonSerializer.Serialize(parsed));
        Assert.Contains("'" + Phase2DataSeeder.RuleVersion2Id + "', '2.0.0', 'Phase 2 Explicit Rules'", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM \"RuleVersions\" WHERE \"IsActive\")", sql, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT (\"Id\") DO NOTHING", sql, StringComparison.Ordinal);
        // Executable statements: one INSERT, no UPDATE/DELETE/DDL (historical rows are never touched).
        var statements = Statements();
        Assert.Single(Regex.Matches(statements, @"\bINSERT\b", RegexOptions.IgnoreCase));
        Assert.DoesNotMatch(new Regex(@"\b(UPDATE|DELETE|DROP|ALTER|TRUNCATE|GRANT|REVOKE|CREATE)\b", RegexOptions.IgnoreCase), statements);
        Assert.DoesNotContain("giujjtscdvtpyjpnceag.supabase.co", statements, StringComparison.Ordinal);
        Assert.False(sql.StartsWith('﻿'));
    }

    [CampaignAuthorityPostgresFact]
    public async Task Applies_once_idempotently_and_refuses_when_another_rule_is_active()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "canonical_rule_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(cs).Options;
            await using (var db = new BlissDbContext(options))
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
            async Task Apply()
            {
                await using var c = new NpgsqlConnection(cs);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(Sql(), c);
                await cmd.ExecuteNonQueryAsync();
            }

            // Empty production shape: exactly one active rule after apply; re-apply is a no-op.
            await Apply();
            await Apply();
            await using (var db = new BlissDbContext(options))
            {
                var rule = await db.RuleVersions.AsNoTracking().SingleAsync();
                Assert.Equal((Phase2DataSeeder.RuleVersion2Id, "2.0.0", true), (rule.Id, rule.Version, rule.IsActive));
                DeterministicRuleEvaluator.ParseDocument(rule.DocumentJson);
                // The automatic reconsideration load now passes the rule gate (no supply/demand here: zero candidates).
                var load = await CommercialReconsideration.LoadAsync(db, DateTime.UtcNow, default);
                Assert.NotNull(load.Result);
                Assert.Equal((Phase2DataSeeder.RuleVersion2Id, 0), (load.Result!.RuleVersionId, load.Result.Candidates.Count));
            }

            // Another active rule present (a different decision pending): the transaction aborts, nothing changes.
            await using (var db = new BlissDbContext(options))
            {
                db.RuleVersions.RemoveRange(db.RuleVersions);
                db.RuleVersions.Add(new RuleVersion { Id = Guid.NewGuid(), Version = "other", Name = "Other", IsActive = true, CreatedAt = DateTime.UtcNow, DocumentJson = "{}" });
                await db.SaveChangesAsync();
            }
            var refused = await Assert.ThrowsAsync<PostgresException>(Apply);
            Assert.Contains("AGM019_T07_CANONICAL_RULE_NOT_ESTABLISHED", refused.MessageText, StringComparison.Ordinal);
            await using (var db = new BlissDbContext(options))
                Assert.Equal("other", (await db.RuleVersions.AsNoTracking().SingleAsync()).Version);
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
