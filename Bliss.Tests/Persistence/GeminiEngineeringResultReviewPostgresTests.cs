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
}
