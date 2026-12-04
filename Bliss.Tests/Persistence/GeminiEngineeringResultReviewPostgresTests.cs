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

public sealed class GeminiEngineeringResultReviewPostgresTests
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

    // Same shape as the pinned engineering client's review-factory packet.
    private static string ReviewEvidence(Guid receiptId, string providerResponseId, string evidenceSha256, string advice) =>
        JsonSerializer.Serialize(new
        {
            pull = new { repository = "Alpha-Galaxy/alpha-shipping-yard-test", pullRequest = 453,
                baseSha = new string('1', 40), headSha = new string('2', 40), state = "merged" },
            checks = new[] { new { name = "offline", id = 1L, conclusion = "success" } },
            factoryReceipt = new { mission_id = "held-discoveries-fixture", job_id = Guid.NewGuid(), run_id = Guid.NewGuid(),
                receipt_id = Guid.NewGuid(), evidence_sha256 = new string('b', 64) },
            recommendation = new { receiptId, providerResponseId, originalHeadSha = new string('2', 40),
                originalObservedAt = "2026-12-04T02:41:55.029Z", evidenceSha256, advice },
            correlationId = Guid.NewGuid(), observedAt = "2026-12-04T09:00:00.000Z"
        });

    [CampaignAuthorityPostgresFact]
    public async Task Result_review_requires_the_exact_persisted_answered_recommendation()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_review_" + Guid.NewGuid().ToString("N");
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
                    foreach (var operation in new Migration[] { new InternalGeminiAdvisoryReceipts(), new GeminiEngineeringEvidence() }
                        .SelectMany(migration => migration.UpOperations).Cast<SqlOperation>())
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
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["GEMINI_API_KEY"] = "fixture-key", ["GEMINI_SECOND_OPINION_ENABLED"] = "YES"
            }).Build();
            // A multi-line answer longer than 1200 bytes, like a real stored recommendation.
            var advice = string.Join("\n", Enumerable.Range(1, 18).Select(i => $"{i}. " + new string('a', 84)));
            Assert.InRange(Encoding.UTF8.GetByteCount(advice), 1500, 1700);
            var calls = 0;
            var answer = new GeminiAdvisoryResult(advice, "fixture-recommendation-response", 524, 443, .001265m);
            async Task<IActionResult> Submit(Guid permit, string topic, string evidence)
            {
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = topic;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = evidence;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = Digest(evidence);
                await using var db = new BlissDbContext(options);
                var controller = new Fixture(db, auth, runtime, config, () => { Interlocked.Increment(ref calls); return answer; });
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                        new Claim("roles", "bliss.operator", ClaimValueTypes.String, auth.Authority, auth.Authority) }, "test", "name", "roles"))
                }};
                return await controller.Advise(new(permit, topic, Digest(evidence)), default);
            }
            await using var verify = new BlissDbContext(options);
            Task<int> Receipts() => verify.Database.SqlQuery<int>(
                $"""SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts" """).SingleAsync();
            async Task Denied(string error, Guid permit, string evidence)
            {
                var before = (calls, await Receipts());
                var conflict = Assert.IsType<ConflictObjectResult>(await Submit(permit, "ENGINEERING_RESULT_REVIEW", evidence));
                Assert.Contains(error, JsonSerializer.Serialize(conflict.Value));
                Assert.Equal(before, (calls, await Receipts()));
            }

            var recommendation = Guid.NewGuid();
            const string original = "{\"pull\":{\"pullRequest\":453},\"checks\":[]}";
            Assert.IsType<OkObjectResult>(await Submit(recommendation, "ENGINEERING_RECOMMENDATION", original));
            Assert.Equal(1, calls);

            var review = Guid.NewGuid();
            string Evidence(Guid? receipt = null, string? response = null, string? sha = null, string? text = null) =>
                ReviewEvidence(receipt ?? recommendation, response ?? answer.ResponseId, sha ?? Digest(original), text ?? advice);
            // No reservation or dispatch unless every link field equals the stored receipt.
            await Denied("GEMINI_RECOMMENDATION_LINK_MISMATCH", review, Evidence(receipt: Guid.NewGuid()));
            await Denied("GEMINI_RECOMMENDATION_LINK_MISMATCH", review, Evidence(response: "another-response"));
            await Denied("GEMINI_RECOMMENDATION_LINK_MISMATCH", review, Evidence(sha: new string('c', 64)));
            // The advice is compared whole: a shortened copy of the stored answer is not the stored answer.
            await Denied("GEMINI_RECOMMENDATION_LINK_MISMATCH", review, Evidence(text: advice[..1200]));
            await Denied("GEMINI_RECOMMENDATION_LINK_REQUIRED", review, Evidence(receipt: review));
            await Denied("GEMINI_RECOMMENDATION_LINK_REQUIRED", review, "{\"pull\":{\"pullRequest\":453}}");

            var exact = Evidence();
            Assert.InRange(Encoding.UTF8.GetByteCount(exact), 1, 4000);
            answer = new GeminiAdvisoryResult("The evidence supports completion.", "fixture-review-response", 900, 60, .000300m);
            Assert.IsType<OkObjectResult>(await Submit(review, "ENGINEERING_RESULT_REVIEW", exact));
            Assert.Equal(2, calls);
            // A repeated request returns the stored receipt without another provider call or reservation.
            var replay = Assert.IsType<OkObjectResult>(await Submit(review, "ENGINEERING_RESULT_REVIEW", exact));
            var payload = JsonSerializer.SerializeToElement(replay.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.True(payload.GetProperty("replay").GetBoolean());
            Assert.False(payload.GetProperty("providerCall").GetBoolean());
            Assert.False(payload.GetProperty("executionAuthorized").GetBoolean());
            Assert.Equal("ANSWERED", payload.GetProperty("receipt").GetProperty("status").GetString());
            Assert.Equal("ENGINEERING_RESULT_REVIEW", payload.GetProperty("receipt").GetProperty("topic").GetString());
            Assert.Equal(Digest(exact), payload.GetProperty("receipt").GetProperty("evidenceSha256").GetString());
            Assert.Equal("fixture-review-response", payload.GetProperty("receipt").GetProperty("providerResponseId").GetString());
            Assert.Equal(2, calls);
            Assert.Equal(2, await Receipts());
            Assert.Equal(.02m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            // The same permit cannot be re-bound to a different evidence snapshot.
            Assert.IsType<ConflictResult>(await Submit(review, "ENGINEERING_RESULT_REVIEW", Evidence()));
            Assert.Equal(2, calls);

            // A recommendation that never produced an accepted answer cannot be reviewed.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN' WHERE "Id" = {recommendation}
                """);
            await Denied("GEMINI_RECOMMENDATION_LINK_MISMATCH", Guid.NewGuid(), Evidence());
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }

    [CampaignAuthorityPostgresFact]
    public async Task Result_review_may_name_three_unknown_reservations_only_exactly()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_review3_" + Guid.NewGuid().ToString("N");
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
                    foreach (var operation in new Migration[] { new InternalGeminiAdvisoryReceipts(), new GeminiEngineeringEvidence() }
                        .SelectMany(migration => migration.UpOperations).Cast<SqlOperation>())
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
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["GEMINI_API_KEY"] = "fixture-key", ["GEMINI_SECOND_OPINION_ENABLED"] = "YES"
            }).Build();
            // A multi-line answer longer than 1200 bytes, like a real stored recommendation.
            var advice = string.Join("\n", Enumerable.Range(1, 18).Select(i => $"{i}. " + new string('a', 84)));
            Assert.InRange(Encoding.UTF8.GetByteCount(advice), 1500, 1700);
            var calls = 0;
            var answer = new GeminiAdvisoryResult(advice, "fixture-recommendation-response", 524, 443, .001265m);
            async Task<IActionResult> Submit(Guid permit, string topic, string evidence)
            {
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = topic;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = evidence;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = Digest(evidence);
                await using var db = new BlissDbContext(options);
                var controller = new Fixture(db, auth, runtime, config, () => { Interlocked.Increment(ref calls); return answer; });
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                        new Claim("roles", "bliss.operator", ClaimValueTypes.String, auth.Authority, auth.Authority) }, "test", "name", "roles"))
                }};
                return await controller.Advise(new(permit, topic, Digest(evidence)), default);
            }
            await using var verify = new BlissDbContext(options);
            Task<int> Receipts() => verify.Database.SqlQuery<int>(
                $"""SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts" """).SingleAsync();
            async Task Denied(string error, Guid permit, string evidence)
            {
                var before = (calls, await Receipts());
                var conflict = Assert.IsType<ConflictObjectResult>(await Submit(permit, "ENGINEERING_RESULT_REVIEW", evidence));
                Assert.Contains(error, JsonSerializer.Serialize(conflict.Value));
                Assert.Equal(before, (calls, await Receipts()));
            }

            var recommendation = Guid.NewGuid();
            const string original = "{\"pull\":{\"pullRequest\":453},\"checks\":[]}";
            Assert.IsType<OkObjectResult>(await Submit(recommendation, "ENGINEERING_RECOMMENDATION", original));
            Assert.Equal(1, calls);
            // Three historical reservations whose outcome is unknown: reserved, never settled.
            var unknowns = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            foreach (var id in unknowns)
                await verify.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status","CreatedAt","FinishedAt")
                    VALUES ({id},'MERCHANT_QUALIFICATION','gemini-3.1-flash-lite',{new string('d', 64)},.01,'UNKNOWN',{DateTime.UtcNow},{DateTime.UtcNow})
                    """);
            Task<string> Unknowns() => verify.Database.SqlQuery<string>($"""
                SELECT coalesce(string_agg("Id"::text || ':' || "Status" || ':' || "ReservedUsd"::text || ':' || coalesce("ActualUsd"::text, 'null')
                    || ':' || "FinishedAt"::text, ',' ORDER BY "Id"), '') AS "Value"
                FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" IN ({unknowns[0]}, {unknowns[1]}, {unknowns[2]})
                """).SingleAsync();
            var historical = await Unknowns();
            var review = Guid.NewGuid();
            var exact = ReviewEvidence(recommendation, answer.ResponseId, Digest(original), advice);
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.AlternateModel;

            // Unnamed UNKNOWN reservations block every new reservation.
            await Denied("AI_COST_RECONCILIATION_REQUIRED", review, exact);
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = review.ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = unknowns[0].ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = unknowns[1].ToString();
            // Two names leave the third unresolved.
            await Denied("AI_COST_RECONCILIATION_REQUIRED", review, exact);
            // A third name must be distinct, beside a second, and not the permit itself.
            foreach (var bad in new[] { unknowns[0], unknowns[1], review, Guid.Empty })
            {
                config["GEMINI_SECOND_OPINION_FOLLOWUP_THIRD_UNKNOWN_ID"] = bad.ToString();
                await Denied("GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", review, exact);
            }
            config["GEMINI_SECOND_OPINION_FOLLOWUP_THIRD_UNKNOWN_ID"] = "not-a-guid";
            await Denied("GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", review, exact);
            config["GEMINI_SECOND_OPINION_FOLLOWUP_THIRD_UNKNOWN_ID"] = unknowns[2].ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = null;
            await Denied("GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", review, exact);
            config["GEMINI_SECOND_OPINION_FOLLOWUP_SECOND_UNKNOWN_ID"] = unknowns[1].ToString();
            // Only the alternate model may carry named prior reservations beyond the first.
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = null;
            await Denied("GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", review, exact);
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.AlternateModel;
            // The third name is scoped to a result review: another topic with the same names is refused.
            var other = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = other.ToString();
            var beforeOther = (calls, await Receipts());
            var otherTopic = Assert.IsType<ConflictObjectResult>(await Submit(other, "MERCHANT_QUALIFICATION", "fixture"));
            Assert.Contains("GEMINI_EXACT_RECOVERY_PERMIT_REQUIRED", JsonSerializer.Serialize(otherTopic.Value));
            Assert.Equal(beforeOther, (calls, await Receipts()));
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = review.ToString();
            // Every named receipt must still be an unsettled UNKNOWN at its original reservation.
            var finished = await verify.Database.SqlQuery<DateTime>($"""
                SELECT "FinishedAt" AS "Value" FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" = {unknowns[2]}
                """).SingleAsync();
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'RESERVED', "FinishedAt" = NULL WHERE "Id" = {unknowns[2]}
                """);
            await Denied("AI_COST_RECONCILIATION_REQUIRED", review, exact);
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN', "FinishedAt" = {finished}, "ActualUsd" = .02 WHERE "Id" = {unknowns[2]}
                """);
            await Denied("AI_COST_RECONCILIATION_REQUIRED", review, exact);
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "ActualUsd" = NULL WHERE "Id" = {unknowns[2]}
                """);
            Assert.Equal(historical, await Unknowns());
            // Shared capacity still applies unless the owner names this exact permit as the capacity exception.
            runtime.ControlledAi.MaxCallsPerDay = 1;
            await Denied("AI_BUDGET_UNAVAILABLE", review, exact);
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = Guid.NewGuid().ToString();
            await Denied("AI_BUDGET_UNAVAILABLE", review, exact);
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = review.ToString();

            answer = new GeminiAdvisoryResult("The evidence supports completion.", "fixture-review-response", 900, 60, .000300m);
            Assert.IsType<OkObjectResult>(await Submit(review, "ENGINEERING_RESULT_REVIEW", exact));
            Assert.Equal(2, calls);
            var replay = Assert.IsType<OkObjectResult>(await Submit(review, "ENGINEERING_RESULT_REVIEW", exact));
            var payload = JsonSerializer.SerializeToElement(replay.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.True(payload.GetProperty("replay").GetBoolean());
            Assert.Equal(GeminiSecondOpinionProvider.AlternateModel, payload.GetProperty("receipt").GetProperty("model").GetString());
            Assert.Equal(2, calls);
            // Historical receipts are byte-for-byte unchanged; the ledger counts the new reservation once.
            Assert.Equal(historical, await Unknowns());
            await verify.Entry(await verify.ControlledAiBudgetLedgers.SingleAsync()).ReloadAsync();
            Assert.Equal(.02m, (await verify.ControlledAiBudgetLedgers.SingleAsync()).ReservedUsd);
            // The policy is exact to this permit: any other new reservation is still blocked.
            runtime.ControlledAi.MaxCallsPerDay = 10;
            await Denied("AI_COST_RECONCILIATION_REQUIRED", Guid.NewGuid(), ReviewEvidence(recommendation, answer.ResponseId, Digest(original), advice));
            Assert.Equal(2, calls);
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }
}
