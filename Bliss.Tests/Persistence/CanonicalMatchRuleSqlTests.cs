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
        // The in-transaction assertion pins the exact stored document by digest (column is text, so md5 is over the bytes).
        Assert.Equal("7348b807ae7dcfe388b9a065e1e848f9", Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(document))).ToLowerInvariant());
        Assert.Contains("md5(\"DocumentJson\") = '7348b807ae7dcfe388b9a065e1e848f9'", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("IS NOT NULL", Statements(), StringComparison.Ordinal);
        Assert.Contains("bkutbglzivfdnoerigyb", sql, StringComparison.Ordinal);
        // Executable statements: one INSERT, no UPDATE/DELETE/DDL (historical rows are never touched).
        var statementsText = Statements();
        Assert.Single(Regex.Matches(statementsText, @"\bINSERT\b", RegexOptions.IgnoreCase));
        Assert.DoesNotMatch(new Regex(@"\b(UPDATE|DELETE|DROP|ALTER|TRUNCATE|GRANT|REVOKE|CREATE)\b", RegexOptions.IgnoreCase), statementsText);
        Assert.DoesNotContain("supabase.co", statementsText, StringComparison.Ordinal);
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
            // Production carries EF migration history; the preflight reads it.
            await using (var c = new NpgsqlConnection(cs))
            {
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL); "
                    + "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20261205010000_CreatorIndustryEvidence', '10.0.0');", c);
                await cmd.ExecuteNonQueryAsync();
            }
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

            // Same id and version but a non-canonical document (active, or the canonical one but inactive): refused, unchanged.
            foreach (var (document, active) in new[] { (Phase2DataSeeder.RuleDocumentJson.ReplaceLineEndings("\n").Replace("10000", "1000"), true),
                (Phase2DataSeeder.RuleDocumentJson.ReplaceLineEndings("\r\n"), true), (Phase2DataSeeder.RuleDocumentJson.ReplaceLineEndings("\n"), false) })
            {
                await using (var db = new BlissDbContext(options))
                {
                    db.RuleVersions.RemoveRange(db.RuleVersions);
                    await db.SaveChangesAsync();
                    db.RuleVersions.Add(new RuleVersion { Id = Phase2DataSeeder.RuleVersion2Id, Version = "2.0.0", Name = "Phase 2 Explicit Rules",
                        IsActive = active, CreatedAt = DateTime.UtcNow, DocumentJson = document });
                    await db.SaveChangesAsync();
                }
                var noncanonical = await Assert.ThrowsAsync<PostgresException>(Apply);
                Assert.Contains("AGM019_T07_CANONICAL_RULE_NOT_ESTABLISHED", noncanonical.MessageText, StringComparison.Ordinal);
                await using (var db = new BlissDbContext(options))
                {
                    var kept = await db.RuleVersions.AsNoTracking().SingleAsync();
                    Assert.Equal((document, active), (kept.DocumentJson, kept.IsActive));
                }
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
