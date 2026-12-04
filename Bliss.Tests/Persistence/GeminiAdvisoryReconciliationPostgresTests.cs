using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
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
using Input = Bliss.Api.Operations.GeminiAdvisoryReconciliation.Input;

namespace Bliss.Tests.Persistence;

public sealed class GeminiAdvisoryReconciliationPostgresTests
{
    private sealed class Advisory(BlissDbContext db, BlissAuthenticationOptions auth,
        BlissRuntimeOptions runtime, IConfiguration config, Action dispatched)
        : StaffGeminiAdvisoryController(db, auth, runtime, config)
    {
        protected override Task<GeminiAdvisoryResult> DispatchAsync(string prompt, string key, decimal reserve, string model, CancellationToken ct)
        {
            dispatched();
            return Task.FromResult(new GeminiAdvisoryResult("Fixture advice.", "fixture-response", 10, 10, .000100m));
        }
    }

    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string Proof = new('a', 64);

    // July: Pacific daylight time, so a Pacific day starts at 07:00 UTC.
    private static Input Hour(Guid id, string hour, decimal? actual = 0m, decimal? expected = null, string status = "UNKNOWN", string? proof = null) =>
        new(id, status, expected, actual, "USD", proof ?? Proof, "fixture-billing-project", GeminiAdvisoryReconciliation.UtcHour,
            Utc(hour), Utc(hour).AddHours(1), Utc("2026-08-20T00:00:00Z"), true, true, true, true);
    private static Input Day(Guid id, string day, decimal? actual = 0m, string status = "UNKNOWN") =>
        new(id, status, null, actual, "USD", Proof, "fixture-billing-project", GeminiAdvisoryReconciliation.PacificDay,
            Utc(day), Utc(day).AddDays(1), Utc("2026-08-20T00:00:00Z"), true, true, true, true);

    [Fact]
    public void Only_exact_reviewed_evidence_forms_a_permit()
    {
        var id = Guid.NewGuid();
        var exact = Hour(id, "2026-07-10T10:00:00Z");
        Assert.NotNull(GeminiAdvisoryReconciliation.PermitSha256(exact));
        Assert.Equal(GeminiAdvisoryReconciliation.PermitSha256(exact), GeminiAdvisoryReconciliation.PermitSha256(exact with { }));
        Assert.NotEqual(GeminiAdvisoryReconciliation.PermitSha256(exact), GeminiAdvisoryReconciliation.PermitSha256(exact with { ActualUsd = .000001m }));
        Assert.NotEqual(GeminiAdvisoryReconciliation.PermitSha256(exact), GeminiAdvisoryReconciliation.PermitSha256(exact with { EvidenceSha256 = new string('b', 64) }));
        // Every review statement is required; none may be skipped.
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ProjectAndSkuCoverageReviewed = false }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { UnroundedGrossCostReviewed = false }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { CompletenessAndAdjustmentsReviewed = false }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { OtherUsageExcludedReviewed = false }));
        // No amount, an amount finer than the ledger stores, or another currency is not an exact charge.
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ActualUsd = null }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ActualUsd = .0000001m }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ActualUsd = -1m }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { Currency = "PHP" }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { EvidenceSha256 = "" }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { BillingProjectId = "" }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ExpectedStatus = "RESERVED" }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { ExpectedActualUsd = 0m }));
        // The window must be whole billing buckets, and the evidence taken after it closed.
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { WindowStart = Utc("2026-07-10T10:03:00Z") }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { WindowEnd = exact.WindowStart }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { EvidenceCapturedAt = Utc("2026-07-10T10:30:00Z") }));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(exact with { Granularity = "UTC_DAY" }));
        // Daily reports are US Pacific days: 07:00 UTC in July, 08:00 UTC in December, never UTC midnight.
        Assert.NotNull(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-07-10T07:00:00Z")));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-07-10T08:00:00Z")));
        Assert.Null(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-07-10T00:00:00Z")));
        Assert.NotNull(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-12-04T08:00:00Z") with { EvidenceCapturedAt = Utc("2027-01-20T00:00:00Z") }));
        // The day the clocks change is 25 hours long.
        Assert.Null(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-11-01T07:00:00Z") with { EvidenceCapturedAt = Utc("2027-01-20T00:00:00Z") }));
        Assert.NotNull(GeminiAdvisoryReconciliation.Detail(Day(id, "2026-11-01T07:00:00Z") with { WindowEnd = Utc("2026-11-02T08:00:00Z"), EvidenceCapturedAt = Utc("2027-01-20T00:00:00Z") }));
        Assert.Equal("OVER_RESERVATION", GeminiAdvisoryReconciliation.Status(.010001m, .01m));
        Assert.Equal("EXTERNAL_RECONCILED", GeminiAdvisoryReconciliation.Status(.01m, .01m));
    }

    [CampaignAuthorityPostgresFact]
    public async Task Reconciliation_records_exact_reviewed_billing_once_and_releases_nothing()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "gemini_recon_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            async Task Apply(params Migration[] migrations)
            {
                await using var db = new BlissDbContext(options);
                var setup = db.Database.GetDbConnection();
                await setup.OpenAsync();
                try
                {
                    foreach (var operation in migrations.SelectMany(migration => migration.UpOperations).Cast<SqlOperation>())
                    {
                        await using var command = setup.CreateCommand();
                        command.CommandText = operation.Sql;
                        await command.ExecuteNonQueryAsync();
                    }
                }
                finally { await setup.CloseAsync(); }
            }
            await using (var db = new BlissDbContext(options))
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
            await Apply(new InternalGeminiAdvisoryReceipts(), new GeminiEngineeringEvidence());

            var auth = new BlissAuthenticationOptions {
                Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
                StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
                ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
            };
            var runtime = ControlledAiProviderTests.Runtime();
            runtime.ControlledAi.MaxCallsPerDay = 10;
            runtime.ControlledAi.DailyBudgetUsd = 1m;
            runtime.ControlledAi.TotalBudgetUsd = 1m;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["GEMINI_API_KEY"] = "fixture-key", ["GEMINI_SECOND_OPINION_ENABLED"] = "YES",
                ["GEMINI_RECONCILIATION_ENABLED"] = "YES"
            }).Build();
            ControllerContext Context(bool staff = true, bool workload = false)
            {
                var http = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", staff ? "staff" : "someone-else"),
                        new Claim("roles", "bliss.operator", ClaimValueTypes.String, auth.Authority, auth.Authority) }, "test", "name", "roles"))
                };
                if (workload)
                    http.Items[typeof(GeminiEngineeringWorkload).GetField("VerifiedMarker", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!] = true;
                return new ControllerContext { HttpContext = http };
            }
            async Task<IActionResult> Send(Input input, bool permit = true, bool staff = true, bool workload = false)
            {
                config["GEMINI_RECONCILIATION_PERMIT_SHA256"] = permit ? GeminiAdvisoryReconciliation.PermitSha256(input) : new string('0', 64);
                await using var db = new BlissDbContext(options);
                var controller = new StaffGeminiReconciliationController(db, auth, config) { ControllerContext = Context(staff, workload) };
                return await controller.Reconcile(input, default);
            }
            var calls = 0;
            async Task<IActionResult> Dispatch()
            {
                var permit = Guid.NewGuid();
                config["GEMINI_SECOND_OPINION_AUTHORIZATION_ID"] = permit.ToString();
                config["GEMINI_SECOND_OPINION_AUTHORIZED_TOPIC"] = "CREATIVE_REVIEW";
                await using var db = new BlissDbContext(options);
                var controller = new Advisory(db, auth, runtime, config, () => calls++) { ControllerContext = Context() };
                return await controller.Advise(new(permit, "CREATIVE_REVIEW"), default);
            }
            await using var verify = new BlissDbContext(options);
            async Task<Guid> Receipt(string status, string created, decimal? actual = null)
            {
                var id = Guid.NewGuid();
                var at = Utc(created).UtcDateTime;
                DateTime? finished = status == "RESERVED" ? null : at.AddSeconds(5);
                await verify.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InternalGeminiAdvisoryReceipts" ("Id","Topic","Model","ActorHash","ReservedUsd","Status",
                        "ProviderResponseId","InputTokens","OutputTokens","MeteredEstimateUsd","Advice","ActualUsd","CreatedAt","FinishedAt")
                    VALUES ({id},'CREATIVE_REVIEW','fixture-model',{new string('f', 64)},0.01,{status},
                        {(status == "ANSWERED" ? "fixture" : null)},{(status == "ANSWERED" ? 1 : (int?)null)},
                        {(status == "ANSWERED" ? 1 : (int?)null)},{(status == "ANSWERED" ? .001m : (decimal?)null)},
                        {(status == "ANSWERED" ? "Stored advice." : null)},{actual},{at},{finished})
                    """);
                return id;
            }
            Task<int> Audits(Guid? id = null) => verify.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "InternalGeminiAdvisoryReconciliations"
                WHERE {id}::uuid IS NULL OR "ReceiptId" = {id}
                """).SingleAsync();
            Task<string> State(Guid id) => verify.Database.SqlQuery<string>($"""
                SELECT "Status" || ':' || "ReservedUsd"::text || ':' || COALESCE("ActualUsd"::text, 'null') AS "Value"
                FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" = {id}
                """).SingleAsync();
            async Task<string> Counters()
            {
                await using var db = new BlissDbContext(options);
                var total = await db.ControlledAiBudgetLedgers.SingleAsync();
                var days = await db.ControlledAiDailyUsage.OrderBy(x => x.Day).ToArrayAsync();
                return $"{total.Calls}:{total.ReservedUsd}|" + string.Join(",", days.Select(x => $"{x.Day:yyyy-MM-dd}:{x.Calls}:{x.ReservedUsd}"));
            }
            async Task Refused(string error, Input input, bool permit = true)
            {
                var before = (await Audits(), await State(input.ReceiptId == Guid.Empty ? Guid.NewGuid() : input.ReceiptId).ContinueWith(t => t.IsFaulted ? "" : t.Result), await Counters());
                var result = Assert.IsAssignableFrom<ObjectResult>(await Send(input, permit));
                Assert.Contains(error, JsonSerializer.Serialize(result.Value));
                Assert.InRange(result.StatusCode ?? 0, 400, 409);
                Assert.Equal(before, (await Audits(), await State(input.ReceiptId).ContinueWith(t => t.IsFaulted ? "" : t.Result), await Counters()));
            }
            static JsonElement Body(IActionResult result)
            {
                var ok = result as OkObjectResult;
                Assert.True(ok is not null, JsonSerializer.Serialize((result as ObjectResult)?.Value));
                return JsonSerializer.SerializeToElement(ok!.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }

            // Failed calls, one answered call and one call still in flight.
            var failed = await Receipt("UNKNOWN", "2026-07-10T10:03:46Z");
            var sameHour = await Receipt("UNKNOWN", "2026-07-10T10:40:00Z");
            var sameDay = await Receipt("UNKNOWN", "2026-07-10T15:00:00Z");
            var answered = await Receipt("ANSWERED", "2026-07-10T02:41:00Z");
            var inFlight = await Receipt("RESERVED", "2026-07-12T12:00:00Z");
            var afterInFlight = await Receipt("UNKNOWN", "2026-07-12T13:00:00Z");
            var unaudited = await Receipt("UNKNOWN", "2026-07-06T12:00:00Z", .004m);
            verify.Add(new ControlledAiBudgetLedger { Calls = 7, ReservedUsd = .07m });
            verify.Add(new ControlledAiDailyUsage { Day = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc), Calls = 4, ReservedUsd = .04m });
            await verify.SaveChangesAsync();
            var counters = await Counters();

            // Before the additive migration nothing can be recorded.
            var early = Assert.IsType<ConflictObjectResult>(await Send(Hour(sameDay, "2026-07-10T15:00:00Z")));
            Assert.Contains("GEMINI_RECONCILIATION_SCHEMA_REQUIRED", JsonSerializer.Serialize(early.Value));
            await Apply(new InternalGeminiAdvisoryReconciliations());

            // Staff only. A verified workload identity and an unapproved subject are refused before any read.
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Send(Hour(sameDay, "2026-07-10T15:00:00Z"), workload: true)).StatusCode);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Send(Hour(sameDay, "2026-07-10T15:00:00Z"), staff: false)).StatusCode);
            // Insufficient billing review, or a request the configured permit does not name exactly.
            await Refused("GEMINI_BILLING_PROOF_INSUFFICIENT", Hour(sameDay, "2026-07-10T15:00:00Z") with { CompletenessAndAdjustmentsReviewed = false });
            await Refused("GEMINI_BILLING_PROOF_INSUFFICIENT", Hour(sameDay, "2026-07-10T15:00:00Z") with { EvidenceCapturedAt = DateTimeOffset.UtcNow.AddDays(1) });
            await Refused("GEMINI_EXACT_RECONCILIATION_PERMIT_REQUIRED", Hour(sameDay, "2026-07-10T15:00:00Z"), permit: false);
            config["GEMINI_RECONCILIATION_ENABLED"] = "NO";
            await Refused("GEMINI_EXACT_RECONCILIATION_PERMIT_REQUIRED", Hour(sameDay, "2026-07-10T15:00:00Z"));
            config["GEMINI_RECONCILIATION_ENABLED"] = "YES";
            // Ambiguous attribution: another receipt shares the billing bucket, by hour or by Pacific day.
            await Refused("GEMINI_BILLING_ATTRIBUTION_AMBIGUOUS", Hour(failed, "2026-07-10T10:00:00Z"));
            await Refused("GEMINI_BILLING_ATTRIBUTION_AMBIGUOUS", Day(sameDay, "2026-07-10T07:00:00Z"));
            // The window must contain the whole call; a neighbouring bucket proves nothing about it.
            await Refused("GEMINI_BILLING_WINDOW_MISMATCH", Hour(sameDay, "2026-07-10T16:00:00Z"));
            // Not terminal, not the expected state, absent, or carrying an amount this mechanism never recorded.
            await Refused("GEMINI_RECONCILIATION_CONFLICT", Hour(inFlight, "2026-07-12T12:00:00Z"));
            // A call with no recorded end may have been billed in any later bucket.
            await Refused("GEMINI_BILLING_ATTRIBUTION_AMBIGUOUS", Hour(afterInFlight, "2026-07-12T13:00:00Z"));
            await Refused("GEMINI_RECONCILIATION_CONFLICT", Hour(sameDay, "2026-07-10T15:00:00Z", status: "ANSWERED"));
            await Refused("GEMINI_RECONCILIATION_CONFLICT", Hour(sameDay, "2026-07-10T15:00:00Z", expected: .002m));
            await Refused("GEMINI_RECONCILIATION_CONFLICT", Hour(unaudited, "2026-07-06T12:00:00Z", actual: .005m, expected: .004m));
            await Refused("GEMINI_RECONCILIATION_RECEIPT_NOT_FOUND", Hour(Guid.NewGuid(), "2026-07-10T15:00:00Z"));
            Assert.Equal(0, await Audits());

            // Explicitly verified zero for the one failed call alone in its hour.
            var zero = Hour(sameDay, "2026-07-10T15:00:00Z");
            var first = Body(await Send(zero));
            Assert.False(first.GetProperty("replay").GetBoolean());
            Assert.False(first.GetProperty("providerCall").GetBoolean());
            Assert.False(first.GetProperty("reservationReleased").GetBoolean());
            Assert.Equal("EXTERNAL_RECONCILED", first.GetProperty("reconciliation").GetProperty("outcome").GetString());
            Assert.Equal(1, first.GetProperty("reconciliation").GetProperty("sequence").GetInt32());
            // The response stays UNKNOWN and the reservation stays 0.01; only the actual is known now.
            Assert.Equal("UNKNOWN:0.010000:0.000000", await State(sameDay));
            // An identical repeat changes nothing; another amount or other evidence for the same state is refused.
            Assert.True(Body(await Send(zero)).GetProperty("replay").GetBoolean());
            await Refused("GEMINI_RECONCILIATION_CONFLICT", zero with { ActualUsd = .003m });
            await Refused("GEMINI_RECONCILIATION_CONFLICT", zero with { EvidenceSha256 = new string('b', 64) });
            Assert.Equal(1, await Audits(sameDay));

            // The two other failed calls share an hour and stay unsettled, so dispatch stays blocked.
            Assert.Contains("AI_COST_RECONCILIATION_REQUIRED", JsonSerializer.Serialize(Assert.IsType<ConflictObjectResult>(await Dispatch()).Value));
            Assert.Equal(0, calls);
            Assert.Equal(counters, await Counters());

            // A later provider adjustment is a new audit row naming the amount it replaces.
            var adjusted = Hour(sameDay, "2026-07-10T15:00:00Z", actual: .0007m, expected: 0m, proof: new string('c', 64));
            var second = Body(await Send(adjusted)).GetProperty("reconciliation");
            Assert.Equal(2, second.GetProperty("sequence").GetInt32());
            Assert.Equal(0m, second.GetProperty("previousActualUsd").GetDecimal());
            Assert.Equal("UNKNOWN:0.010000:0.000700", await State(sameDay));
            Assert.True(Body(await Send(adjusted)).GetProperty("replay").GetBoolean());
            // The superseded first permit is not a replay any more and cannot restore the old amount.
            await Refused("GEMINI_RECONCILIATION_CONFLICT", zero);
            Assert.Equal(2, await Audits(sameDay));

            // Two operators submitting the same permit at once record it once.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "InternalGeminiAdvisoryReceipts" SET "CreatedAt" = '2026-07-10T12:10:00Z', "FinishedAt" = '2026-07-10T12:10:05Z'
                WHERE "Id" = {sameHour}
                """);
            var together = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(Hour(failed, "2026-07-10T10:00:00Z"))));
            Assert.Contains(together, result => result is OkObjectResult ok && !Body(ok).GetProperty("replay").GetBoolean());
            Assert.All(together, result => Assert.True(result is OkObjectResult
                || JsonSerializer.Serialize(((ConflictObjectResult)result).Value).Contains("GEMINI_RECONCILIATION_NOT_CONFIRMED")));
            Assert.Equal(1, await Audits(failed));
            Assert.Equal("UNKNOWN:0.010000:0.000000", await State(failed));

            // A failure after the audit insert rolls the audit back with it.
            await verify.Database.ExecuteSqlRawAsync($$"""
                CREATE FUNCTION "{{schema}}".fixture_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'fixture'; END; $$;
                CREATE TRIGGER fixture_refuse BEFORE UPDATE ON "InternalGeminiAdvisoryReceipts" FOR EACH ROW EXECUTE FUNCTION "{{schema}}".fixture_refuse();
                """);
            await Refused("GEMINI_RECONCILIATION_NOT_CONFIRMED", Hour(sameHour, "2026-07-10T12:00:00Z"));
            await verify.Database.ExecuteSqlRawAsync("""DROP TRIGGER fixture_refuse ON "InternalGeminiAdvisoryReceipts" """);
            Assert.Equal(0, await Audits(sameHour));
            Assert.IsType<OkObjectResult>(await Send(Hour(sameHour, "2026-07-10T12:00:00Z")));

            // The audit is append-only for every role that can reach the table.
            foreach (var sql in new[] {
                """UPDATE "InternalGeminiAdvisoryReconciliations" SET "ActualUsd" = 0""",
                """DELETE FROM "InternalGeminiAdvisoryReconciliations" """,
                """TRUNCATE "InternalGeminiAdvisoryReconciliations" """ })
                Assert.Contains("append-only", (await Assert.ThrowsAsync<PostgresException>(() => verify.Database.ExecuteSqlRawAsync(sql))).MessageText);
            Assert.Equal(4, await Audits());

            // Every remaining UNKNOWN receipt now has a recorded actual within its reserve.
            await verify.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "InternalGeminiAdvisoryReceipts" WHERE "Id" IN ({inFlight}, {afterInFlight}, {unaudited})""");
            // Reconciliation released no capacity: the counters are exactly as before.
            Assert.Equal(counters, await Counters());
            // The unresolved-count gate opens with no change to the dispatch code; the new call reserves normally.
            Assert.IsType<OkObjectResult>(await Dispatch());
            Assert.Equal(1, calls);
            await using (var db = new BlissDbContext(options))
            {
                var total = await db.ControlledAiBudgetLedgers.SingleAsync();
                Assert.Equal((8, .08m), (total.Calls, total.ReservedUsd));
            }

            // A true charge above the reservation is recorded, not refused, and blocks further dispatch.
            var over = Body(await Send(Day(answered, "2026-07-09T07:00:00Z", .02m, "ANSWERED"))).GetProperty("reconciliation");
            Assert.Equal("OVER_RESERVATION", over.GetProperty("outcome").GetString());
            Assert.Equal("ANSWERED:0.010000:0.020000", await State(answered));
            Assert.Contains("AI_COST_RECONCILIATION_REQUIRED", JsonSerializer.Serialize(Assert.IsType<ConflictObjectResult>(await Dispatch()).Value));
            Assert.Equal(1, calls);
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin); await drop.ExecuteNonQueryAsync(); }
    }
}
