using Microsoft.EntityFrameworkCore.Migrations;
using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Security;
using InternalGeminiAdvisoryReceipts = Bliss.Infrastructure.Migrations.InternalGeminiAdvisoryReceipts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Bliss.Domain.WeddingPlanner;
using Bliss.Infrastructure.Persistence;
using Bliss.Tests.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

public sealed class ControlledAiPostgresTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_reservations_and_execution_claims_do_not_exceed_quota_or_duplicate_calls(bool sameKey)
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection)) return;
        var schema = "ai_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection); await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var runtime = ControlledAiProviderTests.Runtime(); runtime.ControlledAi.MaxCallsPerDay = 1; runtime.ControlledAi.TotalBudgetUsd = .1m;
            var provider = new ControlledAiLifecycleTests.Provider();
            WeddingPlannerWorkspaceResult workspace; Guid session;
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                var advertiser = new Advertiser { Id = Guid.NewGuid(), Name = "TEST AI concurrency", CreatedAt = DateTime.UtcNow }; db.Add(advertiser); await db.SaveChangesAsync();
                var planner = new WeddingPlannerService(db);
                workspace = await planner.OpenPrimaryWorkspaceAsync(advertiser.Id, "TEST", "workspace", true, null, "OPERATOR", "tester", "test");
                session = (await planner.CreateSessionAsync(workspace.WorkspaceId, "TEST", "session", true, null, "OPERATOR", "tester", "test")).SessionId;
                db.Add(new WeddingPlannerBrandDna { Id = Guid.NewGuid(), WorkspaceId = workspace.WorkspaceId, Version = 1, Status = "CONFIRMED", BrandName = "TEST Brand", IdempotencyKey = "brand", CreatedAt = DateTime.UtcNow }); await db.SaveChangesAsync();
            }
            async Task<string> Submit(int index)
            {
                await using var db = new BlissDbContext(options);
                try
                {
                    var result = await new ControlledAiService(db, runtime, provider).Submit(workspace,
                        new SubmitAiRun("TEXT", session, null, null, "Offer an idea", sameKey ? "same" : $"key-{index}", true), "OPERATOR", "tester", "test", default);
                    return result.Replay ? "REPLAY" : "CREATED";
                }
                catch (WeddingPlannerConflictException) { return "CONFLICT"; }
                catch (AiQuotaException) { return "QUOTA"; }
            }
            var outcomes = await Task.WhenAll(Submit(0), Submit(1)); Assert.Single(outcomes, x => x == "CREATED");
            await using var verify = new BlissDbContext(options);
            var queued = Assert.Single(await verify.ControlledAiRuns.ToListAsync());
            Assert.Equal(1, (await verify.ControlledAiDailyUsage.SingleAsync()).Calls);
            Assert.Equal(.1m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            Assert.Single(await verify.ControlledAiEvents.Where(x => x.Action == "QUEUED").ToListAsync());
            if (sameKey) Assert.Equal("REPLAY", await Submit(0));
            async Task Process()
            {
                await using var db = new BlissDbContext(options);
                await new ControlledAiService(db, runtime, provider).RunOne(default);
            }
            await Task.WhenAll(Process(), Process());
            await verify.Entry(queued).ReloadAsync();
            Assert.Equal("SUCCEEDED_PENDING_REVIEW", queued.Status); Assert.Equal(1, provider.Calls);
            Assert.Single(await verify.ControlledAiEvents.Where(x => x.Action == "RUNNING").ToListAsync());
            Assert.Single(await verify.ControlledAiEvents.Where(x => x.Action == "SUCCEEDED_PENDING_REVIEW").ToListAsync());
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }

    private sealed class AdvisoryFixture(BlissDbContext db, BlissAuthenticationOptions auth,
        BlissRuntimeOptions runtime, IConfiguration config, Func<Task<GeminiAdvisoryResult>> dispatch)
        : StaffGeminiAdvisoryController(db, auth, runtime, config)
    {
        protected override Task<GeminiAdvisoryResult> DispatchAsync(string prompt, string key, decimal reserve, string model, CancellationToken ct) => dispatch();
    }

    [CampaignAuthorityPostgresFact]
    public async Task Gemini_concurrent_permit_is_charged_once_and_never_creates_customer_run()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_test_" + Guid.NewGuid().ToString("N");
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
                var migrations = new Migration[] { new InternalGeminiAdvisoryReceipts() };
                var migrationConnection = db.Database.GetDbConnection();
                await migrationConnection.OpenAsync();
                try
                {
                    foreach (var operation in migrations.SelectMany(migration => migration.UpOperations).Cast<SqlOperation>())
                    {
                        await using var command = migrationConnection.CreateCommand();
                        command.CommandText = operation.Sql;
                        await command.ExecuteNonQueryAsync();
                    }
                }
                finally
                {
                    await migrationConnection.CloseAsync();
                }
            }
            var auth = new BlissAuthenticationOptions {
                Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
                StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
                ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
            };
            var runtime = ControlledAiProviderTests.Runtime();
            runtime.ControlledAi.MaxCallsPerDay = 1;
            runtime.ControlledAi.DailyBudgetUsd = .01m;
            runtime.ControlledAi.TotalBudgetUsd = .01m;
            var permit = Guid.NewGuid();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["GEMINI_API_KEY"] = "fixture-key", ["GEMINI_SECOND_OPINION_ENABLED"] = "YES",
                ["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString(),
                ["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "MERCHANT_QUALIFICATION"
            }).Build();
            var calls = 0;
            async Task<IActionResult> Submit(string role = "bliss.operator", string subject = "staff", string? issuer = null, Guid? authorization = null, bool readOnly = false, string topic = "MERCHANT_QUALIFICATION", string? evidenceSha = null)
            {
                await using var db = new BlissDbContext(options);
                var controller = new AdvisoryFixture(db, auth, runtime, config, async () => {
                    Interlocked.Increment(ref calls);
                    await Task.Delay(25);
                    return new GeminiAdvisoryResult("Review the evidence.", "fixture-response", 100, 30, .000070m);
                });
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", subject),
                        new Claim("roles", role, ClaimValueTypes.String, issuer ?? auth.Authority, issuer ?? auth.Authority) }, "test", "name", "roles"))
                }};
                return readOnly ? await controller.ReadReceipt(default) : await controller.Advise(new(authorization ?? permit, topic, evidenceSha), default);
            }
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Submit("bliss.advertiser")).StatusCode);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Submit(subject: "unapproved")).StatusCode);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Submit(issuer: "https://untrusted.example")).StatusCode);
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: Guid.NewGuid()));
            Assert.IsType<OkObjectResult>(await Submit(readOnly: true));
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Submit(subject: "unapproved", readOnly: true)).StatusCode);
            Assert.Equal(0, calls);
            await Task.WhenAll(Submit(), Submit());
            Assert.Equal(1, calls);
            Assert.IsType<OkObjectResult>(await Submit());
            Assert.IsType<OkObjectResult>(await Submit("bliss.admin"));
            var read = Assert.IsType<OkObjectResult>(await Submit(readOnly: true));
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(read.Value,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.False(payload.GetProperty("providerCall").GetBoolean());
            Assert.False(payload.GetProperty("executionAuthorized").GetBoolean());
            Assert.Equal("ANSWERED", payload.GetProperty("receipt").GetProperty("status").GetString());
            Assert.Equal("fixture-response", payload.GetProperty("receipt").GetProperty("providerResponseId").GetString());
            var createdAt = payload.GetProperty("receipt").GetProperty("createdAt").GetDateTimeOffset();
            var finishedAt = payload.GetProperty("receipt").GetProperty("finishedAt").GetDateTimeOffset();
            Assert.True(createdAt <= finishedAt);
            Assert.Equal(TimeSpan.Zero, createdAt.Offset);
            Assert.Equal(TimeSpan.Zero, finishedAt.Offset);
            Assert.Equal(1, calls);
            // Legacy receipt reads and writes worked before the additive migration.
            Assert.Equal(System.Text.Json.JsonValueKind.Null, payload.GetProperty("receipt").GetProperty("evidenceSha256").ValueKind);
            var engineeringPermit = Guid.NewGuid();
            const string evidence = "Current engineering test evidence.";
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(evidence))).ToLowerInvariant();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = engineeringPermit.ToString();
            config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "ENGINEERING_RECOMMENDATION";
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = evidence;
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = digest;
            // A read identifies the server-configured engineering permit, not caller input.
            // This fixture already consumed the ordinary capacity; reading must not dispatch.
            var diagnostic = Assert.IsType<OkObjectResult>(await Submit(readOnly: true));
            var diagnosticPayload = System.Text.Json.JsonSerializer.SerializeToElement(diagnostic.Value,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            var configured = diagnosticPayload.GetProperty("configured");
            Assert.Equal(engineeringPermit, configured.GetProperty("permit").GetGuid());
            Assert.Equal("ENGINEERING_RECOMMENDATION", configured.GetProperty("topic").GetString());
            Assert.Equal(digest, configured.GetProperty("evidenceSha256").GetString());
            Assert.Equal("ABSENT", diagnosticPayload.GetProperty("durableReceipt").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, diagnosticPayload.GetProperty("receipt").ValueKind);
            Assert.False(diagnosticPayload.GetProperty("providerCall").GetBoolean());
            Assert.False(diagnosticPayload.GetProperty("executionAuthorized").GetBoolean());
            var admission = diagnosticPayload.GetProperty("admission");
            Assert.Equal("CURRENT_BASELINE_ONLY", admission.GetProperty("scope").GetString());
            Assert.False(admission.GetProperty("exceptionConfigured").GetBoolean());
            Assert.False(admission.GetProperty("reconciliationRequired").GetBoolean());
            Assert.Equal("SHARED_CAPACITY_EXHAUSTED", admission.GetProperty("capacity").GetString());
            Assert.Equal(1, calls);
            var missingSchema = Assert.IsType<ConflictObjectResult>(await Submit(authorization: engineeringPermit,
                topic: "ENGINEERING_RECOMMENDATION", evidenceSha: digest));
            Assert.Contains("GEMINI_ENGINEERING_SCHEMA_REQUIRED", System.Text.Json.JsonSerializer.Serialize(missingSchema.Value));
            Assert.Equal(1, calls);
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
            config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "MERCHANT_QUALIFICATION";
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = null;
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = null;
            await using var verify = new BlissDbContext(options);
            // Apply the additive migration only to this disposable test schema.
            var rolloutConnection = verify.Database.GetDbConnection();
            await rolloutConnection.OpenAsync();
            try
            {
                foreach (var operation in new Bliss.Infrastructure.Migrations.GeminiEngineeringEvidence().UpOperations.Cast<SqlOperation>())
                {
                    await using var command = rolloutConnection.CreateCommand();
                    command.CommandText = operation.Sql;
                    await command.ExecuteNonQueryAsync();
                }
            }
            finally { await rolloutConnection.CloseAsync(); }
            Assert.IsType<OkObjectResult>(await Submit(readOnly: true));
            Assert.Empty(await verify.ControlledAiRuns.ToListAsync());
            Assert.Equal(1, (await verify.ControlledAiDailyUsage.SingleAsync()).Calls);
            Assert.Equal(.01m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            var receipt = await verify.Database.SqlQuery<StaffGeminiAdvisoryController.Receipt>($"""
                SELECT "Id","Topic","Model","Status","ReservedUsd","MeteredEstimateUsd","ActualUsd",
                    "ProviderResponseId","InputTokens","OutputTokens","Advice","EvidenceSha256","CreatedAt","FinishedAt",
                    to_jsonb(r)->>'FailureCode' AS "FailureCode" FROM "InternalGeminiAdvisoryReceipts" r
                """).SingleAsync();
            Assert.Equal("ANSWERED", receipt.Status);
            Assert.Null(receipt.FailureCode);
            Assert.Equal("fixture-response", receipt.ProviderResponseId);
            Assert.Equal(.000070m, receipt.MeteredEstimateUsd);
            Assert.Null(receipt.ActualUsd);
            Assert.Equal(createdAt.UtcDateTime, receipt.CreatedAt);
            Assert.Equal(finishedAt.UtcDateTime, receipt.FinishedAt!.Value);
            // A fully reserved ANSWERED receipt with pending actual billing does not
            // consume a second authorization or release its original reservation.
            var nextPermit = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = nextPermit.ToString();
            var capped = Assert.IsType<ConflictObjectResult>(await Submit(authorization: nextPermit));
            Assert.Contains("AI_BUDGET_UNAVAILABLE", System.Text.Json.JsonSerializer.Serialize(capped.Value));
            Assert.Equal(1, calls);
            // Increase only the synthetic fixture limits, never production limits.
            runtime.ControlledAi.MaxCallsPerDay = 2;
            runtime.ControlledAi.DailyBudgetUsd = .02m;
            runtime.ControlledAi.TotalBudgetUsd = .02m;
            Assert.IsType<OkObjectResult>(await Submit(authorization: nextPermit));
            Assert.Equal(2, calls);
            await verify.Entry(await verify.ControlledAiBudgetLedgers.SingleAsync()).ReloadAsync();
            Assert.Equal(.02m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            Assert.Equal(2, await verify.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                WHERE "ActualUsd" IS NULL AND "Status" = 'ANSWERED'
                """).SingleAsync());
            // Unknown unresolved dispatch remains a hard blocker even with capacity.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN'
                WHERE "Id" = {nextPermit}
                """);
            runtime.ControlledAi.MaxCallsPerDay = 3;
            runtime.ControlledAi.DailyBudgetUsd = .03m;
            runtime.ControlledAi.TotalBudgetUsd = .03m;
            var thirdPermit = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = thirdPermit.ToString();
            var blocked = Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            Assert.Contains("AI_COST_RECONCILIATION_REQUIRED", System.Text.Json.JsonSerializer.Serialize(blocked.Value));
            Assert.Equal(2, calls);
            // Only the matching pair can permit a new, separately reserved call.
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = Guid.NewGuid().ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = nextPermit.ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = thirdPermit.ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = permit.ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = nextPermit.ToString();
            runtime.ControlledAi.MaxCallsPerDay = 2;
            var stillCapped = Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            Assert.Contains("AI_BUDGET_UNAVAILABLE", System.Text.Json.JsonSerializer.Serialize(stillCapped.Value));
            runtime.ControlledAi.MaxCallsPerDay = 3;
            // Even the named receipt must not be RESERVED or over its budget.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'RESERVED', "FinishedAt" = NULL
                WHERE "Id" = {nextPermit}
                """);
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN', "FinishedAt" = {DateTime.UtcNow}, "ActualUsd" = .02
                WHERE "Id" = {nextPermit}
                """);
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "ActualUsd" = NULL WHERE "Id" = {nextPermit}
                """);
            Assert.Equal(2, calls);
            // All three shared caps are exhausted; the owner may authorize only
            // the exact follow-up, while the shared ledger continues counting it.
            runtime.ControlledAi.MaxCallsPerDay = 2;
            runtime.ControlledAi.DailyBudgetUsd = .02m;
            runtime.ControlledAi.TotalBudgetUsd = .02m;
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = Guid.NewGuid().ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = thirdPermit.ToString();
            runtime.ControlledAi.Enabled = false;
            var disabled = Assert.IsType<ConflictObjectResult>(await Submit(authorization: thirdPermit));
            Assert.Contains("CONTROLLED_AI_DISABLED", System.Text.Json.JsonSerializer.Serialize(disabled.Value));
            Assert.Equal(2, calls);
            runtime.ControlledAi.Enabled = true;
            Assert.IsType<OkObjectResult>(await Submit(authorization: thirdPermit));
            Assert.IsType<OkObjectResult>(await Submit(authorization: thirdPermit));
            Assert.Equal(3, calls);
            await verify.Entry(await verify.ControlledAiBudgetLedgers.SingleAsync()).ReloadAsync();
            Assert.Equal(.03m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            Assert.Equal(1, await verify.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                WHERE "Id" = {nextPermit} AND "Status" = 'UNKNOWN' AND "ActualUsd" IS NULL
                """).SingleAsync());
            var fourthPermit = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = fourthPermit.ToString();
            runtime.ControlledAi.MaxCallsPerDay = 4;
            runtime.ControlledAi.DailyBudgetUsd = .04m;
            runtime.ControlledAi.TotalBudgetUsd = .04m;
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            Assert.Equal(3, calls);
            // A different model needs a separately named, exact recovery permit.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN'
                WHERE "Id" = {thirdPermit}
                """);
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = fourthPermit.ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = nextPermit.ToString();
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = fourthPermit.ToString();
            runtime.ControlledAi.MaxCallsPerDay = 3;
            runtime.ControlledAi.DailyBudgetUsd = .03m;
            runtime.ControlledAi.TotalBudgetUsd = .03m;
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = thirdPermit.ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.AlternateModel;
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = nextPermit.ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = Guid.NewGuid().ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = thirdPermit.ToString();
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'RESERVED', "FinishedAt" = NULL
                WHERE "Id" = {thirdPermit}
                """);
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fourthPermit));
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN', "FinishedAt" = {DateTime.UtcNow}
                WHERE "Id" = {thirdPermit}
                """);
            Assert.Equal(3, calls);
            var recovery = Assert.IsType<OkObjectResult>(await Submit(authorization: fourthPermit));
            var recoveryPayload = System.Text.Json.JsonSerializer.SerializeToElement(recovery.Value,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.Equal(GeminiSecondOpinionProvider.AlternateModel, recoveryPayload.GetProperty("receipt").GetProperty("model").GetString());
            Assert.IsType<OkObjectResult>(await Submit(authorization: fourthPermit));
            Assert.Equal(4, calls);
            await verify.Entry(await verify.ControlledAiBudgetLedgers.SingleAsync()).ReloadAsync();
            Assert.Equal(.04m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            Assert.Equal(2, await verify.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts"
                WHERE "Status" = 'UNKNOWN' AND "ActualUsd" IS NULL
                """).SingleAsync());
            var fifthPermit = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = fifthPermit.ToString();
            Assert.IsType<ConflictObjectResult>(await Submit(authorization: fifthPermit));
            Assert.Equal(4, calls);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
