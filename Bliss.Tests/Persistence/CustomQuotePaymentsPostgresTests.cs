using System.Net;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Migrations;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891 stage 5 schema on a throwaway database (stage 2 + stage 5 SQL): instructions are bound to the current
// accepted offer and serialized per quote; request snapshots must hash and be bound; attempts are sequential and need
// terminal evidence; bindings and payment links are unique; settlement requires a pre-recorded session and a linked
// PaymentIntent of the same offer; everything is append-only; rollback refuses with evidence and restores stage 2.
public sealed class CustomQuotePaymentsPostgresTests
{
    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        // bliss_ci (PostgreSQL 16) and the PostgreSQL 18 job's own disposable loopback database.
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci" or "task3b_disposable_ci"))
            throw new InvalidOperationException("Custom quote payment tests require a loopback campaign_test or bliss_ci fixture.");
    }

    private static readonly Guid OfferId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid QuoteId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly string Digest = new('d', 64);

    [CampaignAuthorityPostgresFact]
    public async Task Payment_evidence_is_bound_sequential_unique_and_settles_only_against_pre_recorded_identities()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_pay_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        var target = builder.ConnectionString;
        try
        {
            async Task<int> Exec(string sql, params (string, object)[] args)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
                return await cmd.ExecuteNonQueryAsync();
            }
            async Task Refused(string code, string sql, params (string, object)[] args)
            {
                var e = await Assert.ThrowsAsync<PostgresException>(() => Exec(sql, args));
                Assert.Contains(code, e.MessageText + "|" + e.ConstraintName);
            }

            await Exec(CustomQuotePersistence.UpSql);
            await Exec(CustomQuotePayments.UpSql);
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await Exec("""
                INSERT INTO commercial.custom_quote_offers(id,quote_id,version_number,advertiser_id,order_reference,market_country,market_profile_id,
                 currency_code,subtotal_minor,margin_basis_points,margin_minor,tax_jurisdiction,tax_basis_points,tax_source_reference,tax_minor,amount_minor,
                 cost_evidence,issued_at,expires_at,binding_digest,issued_by_subject,approval_decision_id,idempotency_key)
                VALUES(@id,@q,1,'33333333-3333-4333-8333-333333333333','AQ-TEST-V1','PH',gen_random_uuid(),'PHP',100000,0,0,'PH',0,'synthetic',0,
                 100000,'[{}]',@iss,@exp,@dig,'staff-test',gen_random_uuid(),'k1')
                """, ("id", OfferId), ("q", QuoteId), ("iss", now.AddHours(-1).UtcDateTime), ("exp", now.AddDays(10).UtcDateTime), ("dig", Digest));
            await Exec("""
                INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key)
                VALUES(@id,'33333333-3333-4333-8333-333333333333','customer-test',@dig,'a1')
                """, ("id", OfferId), ("dig", Digest));

            var offer = new QuoteOffer(QuoteId, 1, Guid.Parse("33333333-3333-4333-8333-333333333333"), "AQ-TEST-V1", 100000, "PHP",
                now.AddHours(-1), now.AddDays(10));
            PaymentInstructionPlan Plan(int attempt) => CustomQuotePayment.Plan(offer, OfferId, Digest, now.AddMinutes(-5), 1, DateTimeOffset.UtcNow, attempt);
            const string Insert = """
                INSERT INTO commercial.custom_quote_payment_instructions(id,offer_id,attempt,provider,provider_idempotency_key,provider_amount,provider_currency,
                 session_expires_at,request_snapshot,request_sha256,prepared_by)
                VALUES(@id,@offer,@n,'STRIPE',@key,@amt,@cur,@exp,@snap,@sha,'staff-test')
                """;
            // Columns default to the plan's own values; a test overrides one to model a mismatch with the persisted request.
            (string, object)[] Args(Guid id, int n, string? key = null, string? cur = null, long? amount = null, string? snap = null, string? sha = null,
                DateTimeOffset? expires = null)
            {
                var plan = Plan(n);
                var text = snap ?? CustomQuotePayment.RequestSnapshot(plan);
                return [("id", id), ("offer", OfferId), ("n", n), ("key", key ?? plan.ProviderIdempotencyKey), ("cur", cur ?? plan.ProviderCurrency),
                    ("amt", amount ?? plan.ProviderAmount), ("exp", (expires ?? plan.ProviderSessionExpiresAt).UtcDateTime), ("snap", text),
                    ("sha", sha ?? CustomQuotePayment.Sha256(text))];
            }
            // A typed request snapshot that differs from the authoritative offer in one field.
            string Tampered(Func<string, string> edit) => edit(CustomQuotePayment.RequestSnapshot(Plan(1)));

            await Refused("CURRENCY_MISMATCH", Insert, Args(Guid.NewGuid(), 1, cur: "usd"));
            await Refused("AMOUNT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, amount: 1));
            // Factory reproducers: stored 100000/php while the request says 1/usd; request expiry != column expiry.
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1,
                snap: Tampered(x => x.Replace("\"unit_amount\":100000", "\"unit_amount\":1").Replace("\"currency\":\"php\"", "\"currency\":\"usd\""))));
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, expires: QuoteBinding.WholeSeconds(DateTimeOffset.UtcNow.AddHours(2))));
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, snap: Tampered(x => x.Replace("\"alpha_quote_version\":\"1\"", "\"alpha_quote_version\":\"2\""))));
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, snap: Tampered(x => x.Replace("{\"cancel_url\"", "{\"discount\":1,\"cancel_url\""))));
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, snap: "{\"unbound\":true}"));
            // Return links: Factory null-URL reproducer (fail-open NOT LIKE), a foreign host, a lookalike suffix, a non-default port,
            // and a pair split across two authorized origins are all refused; only an exact same-origin company pair is accepted.
            const string App = "https://app.alphacreativecontent.com/advertiser-dashboard.html?custom_quote_checkout=";
            foreach (var edit in new Func<string, string>[]
            {
                x => x.Replace("\"success_url\":\"" + App + "returned\"", "\"success_url\":null"),
                x => x.Replace("\"cancel_url\":\"" + App + "cancelled\"", "\"cancel_url\":null"),
                x => x.Replace(App + "returned", "https://attacker.example/advertiser-dashboard.html?custom_quote_checkout=returned"),
                x => x.Replace(App + "returned", "https://app.alphacreativecontent.com.attacker.example/advertiser-dashboard.html?custom_quote_checkout=returned"),
                x => x.Replace(App + "cancelled", "https://app.alphacreativecontent.com:8443/advertiser-dashboard.html?custom_quote_checkout=cancelled"),
                x => x.Replace(App + "cancelled", "https://alphacreativecontent.com/advertiser-dashboard.html?custom_quote_checkout=cancelled"),
                x => x.Replace(App + "returned", "http://app.alphacreativecontent.com/advertiser-dashboard.html?custom_quote_checkout=returned"),
            })
            {
                var tampered = Tampered(edit);
                Assert.NotEqual(CustomQuotePayment.RequestSnapshot(Plan(1)), tampered);
                await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, snap: tampered));
            }
            await Refused("SNAPSHOT_MISMATCH", Insert, Args(Guid.NewGuid(), 1, key: CustomQuotePayment.IdempotencyKey(OfferId, 2)));
            await Refused("ATTEMPT_NOT_SEQUENTIAL", Insert, Args(Guid.NewGuid(), 2));
            await Refused("custom_quote_payment_instructions_check", Insert, Args(Guid.NewGuid(), 1, sha: new string('0', 64)));   // snapshot hash

            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            await Exec(Insert, Args(first, 1));
            await Refused("PREVIOUS_NOT_TERMINAL", Insert, Args(Guid.NewGuid(), 2));
            const string Event = "INSERT INTO commercial.custom_quote_payment_events VALUES(gen_random_uuid(),@i,'STRIPE',@e,@kind,@pi,clock_timestamp())";
            await Refused("BINDING_REQUIRED", Event, ("i", first), ("e", "evt_0"), ("kind", "SESSION_EXPIRED_UNPAID"), ("pi", DBNull.Value));
            const string Bind = "INSERT INTO commercial.custom_quote_payment_bindings(instruction_id,provider,checkout_session_id) VALUES(@i,@p,@s)";
            await Refused("PROVIDER_MISMATCH", Bind, ("i", first), ("p", "PAYPAL"), ("s", "cs_x"));
            await Exec(Bind, ("i", first), ("p", "STRIPE"), ("s", "cs_1"));
            await Exec(Event, ("i", first), ("e", "evt_1"), ("kind", "SESSION_EXPIRED_UNPAID"), ("pi", DBNull.Value));
            await Exec(Insert, Args(second, 2));
            await Refused("custom_quote_payment_bindings_provider_checkout_session_id_key", Bind, ("i", second), ("p", "STRIPE"), ("s", "cs_1"));
            await Exec(Bind, ("i", second), ("p", "STRIPE"), ("s", "cs_2"));

            // Serialization: a lifecycle writer for attempt 2 waits for an uncommitted expiry on the same quote, then
            // re-reads under the lock (late events are refused for HELD instead).
            await using (var holder = new NpgsqlConnection(target))
            {
                await holder.OpenAsync();
                await using var holdTx = await holder.BeginTransactionAsync();
                await using (var lockIt = new NpgsqlCommand("SELECT commercial.lock_quote(@q)", holder, holdTx))
                {
                    lockIt.Parameters.AddWithValue("q", QuoteId);
                    await lockIt.ExecuteNonQueryAsync();
                }
                var waiting = Exec(Event, ("i", second), ("e", "evt_wait"), ("kind", "PAYMENT_PENDING"), ("pi", DBNull.Value));
                await Task.Delay(750);
                Assert.False(waiting.IsCompleted, "lifecycle writers serialize on the quote lock");
                await holdTx.RollbackAsync();
                await waiting;
            }
            // A late payment event for the closed first attempt is refused; the hold is always recordable.
            await Refused("LATE_HOLD_REQUIRED", Event, ("i", first), ("e", "evt_late"), ("kind", "PAYMENT_LINKED"), ("pi", "pi_late"));
            await Exec(Event, ("i", first), ("e", "evt_hold"), ("kind", "HELD_FOR_RECONCILIATION"), ("pi", DBNull.Value));
            await Refused("NOT_LATEST_ATTEMPT", Bind, ("i", first), ("p", "STRIPE"), ("s", "cs_late"));

            const string Settle = """
                INSERT INTO commercial.custom_quote_receipt_outcomes(id,offer_id,provider,provider_event_id,receipt_id,outcome,provider_payment_reference,
                 amount_minor,currency_code,provider_paid_at,live_mode,observed_at)
                VALUES(gen_random_uuid(),@o,'STRIPE',@e,@s,'MATCHED',@pi,100000,'PHP',clock_timestamp(),true,clock_timestamp())
                """;
            // Metadata alone (no linkage) can never settle.
            await Refused("NOT_PRE_RECORDED", Settle, ("o", OfferId), ("e", "r_1"), ("s", "cs_2"), ("pi", "pi_2"));
            await Refused("custom_quote_payment_events_check", Event, ("i", second), ("e", "evt_2"), ("kind", "PAYMENT_LINKED"), ("pi", DBNull.Value));
            await Exec(Event, ("i", second), ("e", "evt_3"), ("kind", "PAYMENT_LINKED"), ("pi", "pi_2"));
            // The other attempt's session with this attempt's PaymentIntent does not settle.
            await Refused("NOT_PRE_RECORDED", Settle, ("o", OfferId), ("e", "r_2"), ("s", "cs_1"), ("pi", "pi_2"));
            await Exec(Settle, ("o", OfferId), ("e", "r_3"), ("s", "cs_2"), ("pi", "pi_2"));
            await Refused("EXPIRY_AFTER_PAYMENT", Event, ("i", second), ("e", "evt_4"), ("kind", "SESSION_EXPIRED_UNPAID"), ("pi", DBNull.Value));
            await Refused("PAYMENT_IN_PROGRESS", Insert, Args(Guid.NewGuid(), 3));
            await Refused("custom_quote_one_payment_link_per_instruction", Event, ("i", second), ("e", "evt_5"), ("kind", "PAYMENT_LINKED"), ("pi", "pi_3"));

            foreach (var sql in new[] { "UPDATE commercial.custom_quote_payment_bindings SET checkout_session_id='x'",
                         "DELETE FROM commercial.custom_quote_payment_events", "TRUNCATE commercial.custom_quote_payment_instructions CASCADE" })
                await Refused("append-only", sql);

            // Rollback of stage 5 refuses while evidence exists, keeping it.
            await Refused("payment evidence exists", CustomQuotePayments.DownSql);
            await using var check = new NpgsqlConnection(target);
            await check.OpenAsync();
            await using var count = new NpgsqlCommand("SELECT count(*) FROM commercial.custom_quote_payment_instructions", check);
            Assert.Equal(2L, (long)(await count.ExecuteScalarAsync())!);

            // The guarded runner verifies the installed step by definition: exact catalog lines and exact function bodies.
            await Exec("CREATE TABLE public.\"__EFMigrationsHistory\"(\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
            await Exec("INSERT INTO public.\"__EFMigrationsHistory\" VALUES (@a,'10.0.0'),(@b,'10.0.0')",
                ("a", Bliss.Api.Runtime.CustomQuoteIncrementalMigration.MigrationId), ("b", Bliss.Api.Runtime.CustomQuoteIncrementalMigration.PaymentsMigrationId));
            Assert.True(await Bliss.Api.Runtime.CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: false));
            if (!await Bliss.Api.Runtime.CustomQuoteIncrementalMigration.VerifyAsync(target, true, requireEmpty: false))
                Assert.Fail("Stage 2 verification failed after stage 5: " + await DescribeStage2Async(target));
            await Exec("CREATE INDEX unreviewed_extra ON commercial.custom_quote_payment_events(observed_at)");
            Assert.False(await Bliss.Api.Runtime.CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: false));
            await Exec("DROP INDEX commercial.unreviewed_extra");
            Assert.True(await Bliss.Api.Runtime.CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: false));
            await Exec("CREATE OR REPLACE FUNCTION commercial.check_payment_event() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$");
            Assert.False(await Bliss.Api.Runtime.CustomQuoteIncrementalMigration.VerifyPaymentsAsync(target, true, requireEmpty: false));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(connection);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    // Diagnostic detail for a failed stage 2 verification: which function bodies differ, and the trigger and settlement
    // index definitions on the stage 2 tables, as the server reports them.
    private static async Task<string> DescribeStage2Async(string target)
    {
        var parts = new List<string>();
        await using var c = new NpgsqlConnection(target);
        await c.OpenAsync();
        var expected = CustomQuotePayments.FunctionBodies(CustomQuotePersistence.UpSql);
        var stage5 = CustomQuotePayments.FunctionBodies(CustomQuotePayments.UpSql)["check_settlement"];
        await using (var bodies = new NpgsqlCommand("SELECT p.proname, p.prosrc, p.prolang::regproc::text FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='commercial'", c))
        await using (var r = await bodies.ExecuteReaderAsync())
            while (await r.ReadAsync())
                if (expected.TryGetValue(r.GetString(0), out var body) && body != r.GetString(1) && !(r.GetString(0) == "check_settlement" && r.GetString(1) == stage5))
                    parts.Add("BODY_DIFFERS:" + r.GetString(0) + ":len " + r.GetString(1).Length + " vs " + body.Length);
        parts.Add("EXPECTED_BODIES:" + string.Join(",", expected.Keys.OrderBy(x => x)));
        await using (var triggers = new NpgsqlCommand("""
            SELECT string_agg(t.tgname || ':' || t.tgenabled || ':' || t.tgisinternal, ',' ORDER BY t.tgname) FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
            WHERE c.relnamespace='commercial'::regnamespace AND c.relname IN ('custom_quote_offers','custom_quote_acceptances','custom_quote_receipt_outcomes')
            """, c))
            parts.Add("TRIGGERS:" + await triggers.ExecuteScalarAsync());
        await using (var idx = new NpgsqlCommand("""
            SELECT string_agg(c.relname || '=' || coalesce(pg_get_expr(i.indpred, i.indrelid), '') || ':' || i.indisunique || ':' || i.indisvalid, ' ; ')
            FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid WHERE c.relnamespace='commercial'::regnamespace AND c.relname LIKE 'custom_quote_one_settlement%'
            """, c))
            parts.Add("SETTLEMENT_INDEXES:" + await idx.ExecuteScalarAsync());
        await using (var ver = new NpgsqlCommand("SHOW server_version", c)) parts.Add("SERVER:" + await ver.ExecuteScalarAsync());
        return string.Join(" | ", parts);
    }
}
