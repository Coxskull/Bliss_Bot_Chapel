using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Infrastructure.Migrations;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Factory Issue #383, AGM-MCIOI-013 #15: permit b85f057b ended UNKNOWN after GEMINI_HTTP_503, and the
// category was only visible in application logs. It is now persisted on the receipt and returned by GET /receipt.
public sealed class GeminiFailureCodePostgresTests
{
    private sealed class Fixture(BlissDbContext db, BlissAuthenticationOptions auth,
        BlissRuntimeOptions runtime, IConfiguration config, Func<GeminiAdvisoryResult> dispatch)
        : StaffGeminiAdvisoryController(db, auth, runtime, config)
    {
        protected override Task<GeminiAdvisoryResult> DispatchAsync(string prompt, string key, decimal reserve, string model, CancellationToken ct) =>
            Task.FromResult(dispatch());
    }

    private static string Digest(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task Run(bool failureCodeMigration, Func<Func<Func<GeminiAdvisoryResult>, Guid, Task<IActionResult>>,
        Func<Guid, Task<IActionResult>>, BlissDbContext, Task> body)
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_failure_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                var setup = db.Database.GetDbConnection();
                await setup.OpenAsync();
                try
                {
                    var migrations = new List<Migration> { new InternalGeminiAdvisoryReceipts(), new GeminiEngineeringEvidence() };
                    if (failureCodeMigration) migrations.Add(new GeminiFailureCode());
                    foreach (var operation in migrations.SelectMany(migration => migration.UpOperations).Cast<SqlOperation>())
                    {
                        await using var command = setup.CreateCommand();
                        command.CommandText = operation.Sql;
                        await command.ExecuteNonQueryAsync();
                    }
                }
                finally { await setup.CloseAsync(); }
            }
            var auth = new BlissAuthenticationOptions {
                Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
                StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
                ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
            };
            var runtime = ControlledAiProviderTests.Runtime();
            runtime.ControlledAi.MaxCallsPerDay = 10;
            runtime.ControlledAi.DailyBudgetUsd = .10m;
            runtime.ControlledAi.TotalBudgetUsd = .10m;
            const string evidence = "{\"pull\":{\"pullRequest\":453},\"checks\":[]}";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["GEMINI_API_KEY"] = "fixture-key", ["GEMINI_SECOND_OPINION_ENABLED"] = "YES",
                ["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "ENGINEERING_RECOMMENDATION",
                ["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = evidence,
                ["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = Digest(evidence)
            }).Build();
            StaffGeminiAdvisoryController Controller(BlissDbContext db, Func<GeminiAdvisoryResult> dispatch)
            {
                var controller = new Fixture(db, auth, runtime, config, dispatch);
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                        new Claim("roles", "bliss.operator", ClaimValueTypes.String, auth.Authority, auth.Authority) }, "test", "name", "roles"))
                }};
                return controller;
            }
            async Task<IActionResult> Advise(Func<GeminiAdvisoryResult> dispatch, Guid permit)
            {
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                await using var db = new BlissDbContext(options);
                return await Controller(db, dispatch).Advise(new(permit, "ENGINEERING_RECOMMENDATION", Digest(evidence)), default);
            }
            async Task<IActionResult> Read(Guid permit)
            {
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                await using var db = new BlissDbContext(options);
                return await Controller(db, () => throw new InvalidOperationException("no provider call on read")).ReadReceipt(default);
            }
            await using var verify = new BlissDbContext(options);
            await body(Advise, Read, verify);
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }

    private static JsonElement Receipt(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web).GetProperty("receipt");

    [CampaignAuthorityPostgresFact]
    public Task Provider_503_is_persisted_on_the_unknown_receipt_and_returned_by_read() => Run(true, async (advise, read, db) =>
    {
        var permit = Guid.NewGuid();
        var calls = 0;
        var receipt = Receipt(await advise(() => { calls++; throw new AiProviderException("GEMINI_HTTP_503"); }, permit));
        Assert.Equal(1, calls);
        Assert.Equal("UNKNOWN", receipt.GetProperty("status").GetString());
        Assert.Equal("GEMINI_HTTP_503", receipt.GetProperty("failureCode").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("providerResponseId").ValueKind);
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("actualUsd").ValueKind);
        Assert.Equal(.01m, receipt.GetProperty("reservedUsd").GetDecimal());

        // Read-only recovery returns the same category with no provider call.
        var stored = Receipt(await read(permit));
        Assert.Equal("UNKNOWN", stored.GetProperty("status").GetString());
        Assert.Equal("GEMINI_HTTP_503", stored.GetProperty("failureCode").GetString());

        // Replaying the same permit returns the stored receipt; it never dispatches again.
        var replay = Receipt(await advise(() => { calls++; throw new InvalidOperationException("must not run"); }, permit));
        Assert.Equal("GEMINI_HTTP_503", replay.GetProperty("failureCode").GetString());
        Assert.Equal(1, calls);

        // An unclassified exception is stored only as its fixed category, never its message.
        var other = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "InternalGeminiAdvisoryReceipts" SET "ActualUsd" = 0 WHERE "Id" = {permit}
            """);
        var unclassified = Receipt(await advise(() => throw new InvalidOperationException("secret provider body"), other));
        Assert.Equal("GEMINI_UNCLASSIFIED_FAILURE", unclassified.GetProperty("failureCode").GetString());
        Assert.DoesNotContain("secret", unclassified.ToString());

        // The database refuses a failure code on any non-UNKNOWN receipt and any free text.
        // Each statement satisfies every other receipt constraint, so only "gemini_advisory_failure_code" can refuse it.
        foreach (var statement in new[]
        {
            $"UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"Status\" = 'ANSWERED', \"ProviderResponseId\" = 'r', \"InputTokens\" = 1, " +
                $"\"OutputTokens\" = 1, \"MeteredEstimateUsd\" = 0, \"Advice\" = 'a' WHERE \"Id\" = '{other}'",
            $"UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"FailureCode\" = 'provider said: overloaded' WHERE \"Id\" = '{other}'",
            $"UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"FailureCode\" = 'GEMINI_x' WHERE \"Id\" = '{other}'",
            // Plausible, pattern-shaped, but not one of the finite SafeFailureCode categories.
            $"UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"FailureCode\" = 'GEMINI_FAKE_CODE' WHERE \"Id\" = '{other}'"
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(statement));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("gemini_advisory_failure_code", error.ConstraintName);
        }
        // The incremental runner's semantic postcondition accepts the constraint exactly as PostgreSQL renders it.
        var definition = await db.Database.SqlQuery<string>($"""
            SELECT pg_get_constraintdef(oid) AS "Value" FROM pg_constraint
            WHERE conname = 'gemini_advisory_failure_code' AND conrelid = to_regclass('"InternalGeminiAdvisoryReceipts"')
            """).SingleAsync();
        Assert.True(GeminiIncrementalMigration.FailureCodeConstraintMatches(definition), definition);
        Assert.Equal(GeminiIncrementalMigrationSafetyTests.RenderedConstraint(GeminiSecondOpinionProvider.FailureCodes), definition);
        // A valid fixed category on an UNKNOWN receipt is accepted.
        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(
            $"UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"FailureCode\" = 'GEMINI_TIMEOUT' WHERE \"Id\" = '{other}'"));
    });

    [CampaignAuthorityPostgresFact]
    public Task Before_the_additive_migration_unknown_settles_exactly_as_before() => Run(false, async (advise, read, db) =>
    {
        var permit = Guid.NewGuid();
        var receipt = Receipt(await advise(() => throw new AiProviderException("GEMINI_HTTP_503"), permit));
        Assert.Equal("UNKNOWN", receipt.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("failureCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, Receipt(await read(permit)).GetProperty("failureCode").ValueKind);
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts" WHERE "Status" = 'UNKNOWN'
            """).SingleAsync());
    });

    [CampaignAuthorityPostgresFact]
    public Task Rollback_refuses_while_any_failure_diagnostic_is_stored() => Run(true, async (advise, read, db) =>
    {
        var permit = Guid.NewGuid();
        Assert.Equal("GEMINI_HTTP_503", Receipt(await advise(() => throw new AiProviderException("GEMINI_HTTP_503"), permit))
            .GetProperty("failureCode").GetString());
        var down = string.Concat(new GeminiFailureCode().DownOperations.Cast<SqlOperation>().Select(x => x.Sql));
        async Task RollBack()
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync(down);
            await tx.CommitAsync();
        }
        Task<int> Columns() => db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM pg_attribute
            WHERE attrelid = to_regclass('"InternalGeminiAdvisoryReceipts"') AND attname = 'FailureCode' AND NOT attisdropped
            """).SingleAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(RollBack);
        Assert.Contains("cannot be dropped automatically", refused.MessageText);
        Assert.Equal(1, await Columns());
        Assert.Equal("GEMINI_HTTP_503", Receipt(await read(permit)).GetProperty("failureCode").GetString());
        // Only once no diagnostic remains (an explicit, separate owner action) does rollback proceed.
        await db.Database.ExecuteSqlRawAsync("UPDATE \"InternalGeminiAdvisoryReceipts\" SET \"FailureCode\" = NULL");
        await RollBack();
        Assert.Equal(0, await Columns());
    });
}
