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

// AGM-036: one owner-authorized recommendation after the prior Google account became
// inaccessible. Exactly three named historical UNKNOWN reservations are retained, never
// settled; everything else (unresolved receipts, overruns, capacity) still refuses.
public sealed class GeminiAccountTransitionPostgresTests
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

    [CampaignAuthorityPostgresFact]
    public async Task Account_transition_retains_exactly_three_named_unknowns_for_one_recommendation()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_transition_" + Guid.NewGuid().ToString("N");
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
            var calls = 0;
            var answer = new GeminiAdvisoryResult("Proceed with the reviewed change.", "fixture-transition-response", 500, 40, .000900m);
            const string evidence = "{\"pull\":{\"pullRequest\":666},\"checks\":[]}";
            Task<IActionResult> Submit(Guid permit, string topic, string packet)
            {
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = topic;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = packet;
                config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = Digest(packet);
                return Send(permit, topic, packet);
            }
            // Sends with the configuration already in place (safe to run concurrently).
            async Task<IActionResult> Send(Guid permit, string topic, string packet)
            {
                await using var db = new BlissDbContext(options);
                var controller = new Fixture(db, auth, runtime, config, () => { Interlocked.Increment(ref calls); return answer; });
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                        new Claim("roles", "bliss.operator", ClaimValueTypes.String, auth.Authority, auth.Authority) }, "test", "name", "roles"))
                }};
                return await controller.Advise(new(permit, topic, Digest(packet)), default);
            }
            await using var verify = new BlissDbContext(options);
            Task<int> Receipts() => verify.Database.SqlQuery<int>(
                $"""SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReceipts" """).SingleAsync();
            async Task Denied(string expected, Guid permit, string topic = "ENGINEERING_RECOMMENDATION", string packet = evidence)
            {
                var before = (calls, await Receipts());
                var conflict = Assert.IsType<ConflictObjectResult>(await Submit(permit, topic, packet));
                Assert.Contains(expected, JsonSerializer.Serialize(conflict.Value));
                Assert.Contains("\"providerCall\":false", JsonSerializer.Serialize(conflict.Value));
                Assert.Equal(before, (calls, await Receipts()));
            }

            // Three historical reservations from the inaccessible account: reserved, never settled.
            var unknowns = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            foreach (var id in unknowns)
                await verify.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status","CreatedAt","FinishedAt")
                    VALUES ({id},'MERCHANT_QUALIFICATION','gemini-3.1-flash-lite',{new string('d', 64)},.01,'UNKNOWN',{DateTime.UtcNow},{DateTime.UtcNow})
                    """);
            Task<string> Historical() => verify.Database.SqlQuery<string>($"""
                SELECT coalesce(string_agg("Id"::text || ':' || "Status" || ':' || "ReservedUsd"::text || ':' || coalesce("ActualUsd"::text, 'null')
                    || ':' || "FinishedAt"::text, ',' ORDER BY "Id"), '') AS "Value"
                FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" IN ({unknowns[0]}, {unknowns[1]}, {unknowns[2]})
                """).SingleAsync();
            var historical = await Historical();
            // Production-like shared ledger: all seven historical reservations (3 UNKNOWN, 4 ANSWERED) remain counted.
            verify.ControlledAiBudgetLedgers.Add(new Bliss.Domain.Entities.ControlledAiBudgetLedger { Calls = 7, ReservedUsd = .07m, Revision = 7 });
            await verify.SaveChangesAsync();
            async Task<(int Calls, decimal Reserved)> Ledger()
            {
                var row = await verify.ControlledAiBudgetLedgers.SingleAsync();
                await verify.Entry(row).ReloadAsync();
                return (row.Calls, row.ReservedUsd);
            }
            var permit = Guid.NewGuid();
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.Model;

            // Without the binding, the retained UNKNOWNs block every reservation.
            await Denied("AI_COST_RECONCILIATION_REQUIRED", permit);
            string Ids(params Guid[] ids) => string.Join(",", ids);
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_EVIDENCE_SHA256"] = Digest(evidence);
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_UNKNOWN_IDS"] = Ids(unknowns);
            // A binding for another permit does not apply to this one.
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_PERMIT_ID"] = Guid.NewGuid().ToString();
            await Denied("AI_COST_RECONCILIATION_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_PERMIT_ID"] = permit.ToString();

            // The ID list must be exactly three distinct real IDs, none of them the permit.
            foreach (var bad in new[] {
                Ids(unknowns[0], unknowns[1]), Ids(unknowns[0], unknowns[1], unknowns[2], Guid.NewGuid()),
                Ids(unknowns[0], unknowns[1], unknowns[1]), Ids(unknowns[0], unknowns[1], permit),
                Ids(unknowns[0], unknowns[1], Guid.Empty), unknowns[0] + "," + unknowns[1] + ",not-a-guid", "", "*" })
            {
                config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_UNKNOWN_IDS"] = bad;
                await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            }
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_UNKNOWN_IDS"] = Ids(unknowns);
            // Bound to the exact evidence digest.
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_EVIDENCE_SHA256"] = new string('e', 64);
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_EVIDENCE_SHA256"] = null;
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_ACCOUNT_TRANSITION_EVIDENCE_SHA256"] = Digest(evidence);
            // Only a recommendation on the primary model.
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.AlternateModel;
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_AUTHORIZED_MODEL"] = GeminiSecondOpinionProvider.Model;
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit, "MERCHANT_QUALIFICATION", "fixture");
            // Never combined with a follow-up binding or a capacity exception for the same permit.
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = permit.ToString();
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = unknowns[0].ToString();
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_FOLLOWUP_PERMIT_ID"] = null;
            config["GEMINI_SECOND_OPINION_FOLLOWUP_UNKNOWN_ID"] = null;
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = permit.ToString();
            await Denied("GEMINI_ACCOUNT_TRANSITION_PERMIT_REQUIRED", permit);
            config["GEMINI_SECOND_OPINION_CAPACITY_EXCEPTION_PERMIT_ID"] = null;

            // Every named receipt must still be an unsettled UNKNOWN at exactly the original reservation.
            var finished = await verify.Database.SqlQuery<DateTime>($"""
                SELECT "FinishedAt" AS "Value" FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" = {unknowns[2]}
                """).SingleAsync();
            foreach (var mutation in new FormattableString[] {
                $"""UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'RESERVED', "FinishedAt" = NULL WHERE "Id" = {unknowns[2]}""",
                $"""UPDATE "InternalGeminiAdvisoryReceipts" SET "ActualUsd" = 0 WHERE "Id" = {unknowns[2]}""",
                // (The schema pins "ReservedUsd" = 0.01, so a different reservation cannot exist.)
                $"""UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'ANSWERED', "ProviderResponseId" = 'fixture',
                    "InputTokens" = 1, "OutputTokens" = 1, "MeteredEstimateUsd" = .001, "Advice" = 'fixture' WHERE "Id" = {unknowns[2]}""" })
            {
                await verify.Database.ExecuteSqlInterpolatedAsync(mutation);
                await Denied("ACCOUNT_TRANSITION_UNKNOWN_MISMATCH", permit);
                await verify.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'UNKNOWN', "FinishedAt" = {finished},
                        "ActualUsd" = NULL, "MeteredEstimateUsd" = NULL, "ProviderResponseId" = NULL,
                        "InputTokens" = NULL, "OutputTokens" = NULL, "Advice" = NULL WHERE "Id" = {unknowns[2]}
                    """);
            }
            Assert.Equal(historical, await Historical());

            // A fourth unresolved receipt or any overrun still refuses with the binding in place.
            var fourth = Guid.NewGuid();
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status","CreatedAt","FinishedAt")
                VALUES ({fourth},'MERCHANT_QUALIFICATION','gemini-3.1-flash-lite',{new string('d', 64)},.01,'UNKNOWN',{DateTime.UtcNow},{DateTime.UtcNow})
                """);
            await Denied("AI_COST_RECONCILIATION_REQUIRED", permit);
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "Status" = 'ANSWERED', "ProviderResponseId" = 'fixture',
                    "InputTokens" = 1, "OutputTokens" = 1, "MeteredEstimateUsd" = .02, "Advice" = 'fixture' WHERE "Id" = {fourth}
                """);
            await Denied("AI_COST_RECONCILIATION_REQUIRED", permit);
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "MeteredEstimateUsd" = .001 WHERE "Id" = {fourth}
                """);

            // Shared capacity still applies: no bypass.
            runtime.ControlledAi.MaxCallsPerDay = 0;
            await Denied("AI_BUDGET_UNAVAILABLE", permit);
            runtime.ControlledAi.MaxCallsPerDay = 10;
            // 0.075 would admit 0.01 if the retained 0.07 were ignored; retained, 0.07 + 0.01 exceeds it.
            runtime.ControlledAi.TotalBudgetUsd = .075m;
            await Denied("AI_BUDGET_UNAVAILABLE", permit);
            runtime.ControlledAi.TotalBudgetUsd = .10m;
            Assert.Equal((7, .07m), await Ledger());

            // The single authorized recommendation reserves 0.01 once on the primary model, even when
            // the same permit arrives concurrently: at most one provider invocation and one reservation.
            var receiptsBefore = await Receipts();
            config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
            config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "ENGINEERING_RECOMMENDATION";
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE"] = evidence;
            config["GEMINI_SECOND_OPINION_AUTHORIZED_EVIDENCE_SHA256"] = Digest(evidence);
            var together = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(permit, "ENGINEERING_RECOMMENDATION", evidence)));
            Assert.Contains(together, outcome => outcome is OkObjectResult);
            Assert.All(together, outcome => Assert.True(outcome is OkObjectResult or ConflictObjectResult));
            Assert.Equal(1, calls);
            Assert.Equal(receiptsBefore + 1, await Receipts());
            Assert.Equal((8, .08m), await Ledger());
            var replay = Assert.IsType<OkObjectResult>(await Submit(permit, "ENGINEERING_RECOMMENDATION", evidence));
            var payload = JsonSerializer.SerializeToElement(replay.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.True(payload.GetProperty("replay").GetBoolean());
            Assert.Equal(GeminiSecondOpinionProvider.Model, payload.GetProperty("receipt").GetProperty("model").GetString());
            Assert.Equal(.01m, payload.GetProperty("receipt").GetProperty("reservedUsd").GetDecimal());
            Assert.Equal(1, calls);
            // History is byte-for-byte unchanged; the ledger holds only the one new reservation.
            Assert.Equal(historical, await Historical());
            // Replay adds nothing: the retained 0.07 plus exactly one new 0.01.
            Assert.Equal((8, .08m), await Ledger());
            // Exact to this permit: any other new reservation is still blocked by the retained UNKNOWNs.
            await Denied("AI_COST_RECONCILIATION_REQUIRED", Guid.NewGuid());
            Assert.Equal(1, calls);
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }
}
