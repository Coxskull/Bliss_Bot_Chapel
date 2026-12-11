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
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Custom quote payment tests require a loopback campaign_test or bliss_ci fixture.");
    }

    private static readonly Guid OfferId = Guid.Parse("11111111-1111-4111-8111-111111111111");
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
                VALUES(@id,gen_random_uuid(),1,'33333333-3333-4333-8333-333333333333','AQ-TEST-V1','PH',gen_random_uuid(),'PHP',100000,0,0,'PH',0,'synthetic',0,
                 100000,'[{}]',@iss,@exp,@dig,'staff-test',gen_random_uuid(),'k1')
                """, ("id", OfferId), ("iss", now.AddHours(-1).UtcDateTime), ("exp", now.AddDays(10).UtcDateTime), ("dig", Digest));
            await Exec("""
                INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key)
                VALUES(@id,'33333333-3333-4333-8333-333333333333','customer-test',@dig,'a1')
                """, ("id", OfferId), ("dig", Digest));

            var offer = new QuoteOffer(Guid.NewGuid(), 1, Guid.Parse("33333333-3333-4333-8333-333333333333"), "AQ-TEST-V1", 100000, "PHP",
                now.AddHours(-1), now.AddDays(10));
            string Snapshot(int attempt) => CustomQuotePayment.RequestSnapshot(CustomQuotePayment.Plan(offer, OfferId, Digest, now.AddMinutes(-5), 1, now, attempt));
            const string Insert = """
                INSERT INTO commercial.custom_quote_payment_instructions(id,offer_id,attempt,provider,provider_idempotency_key,provider_amount,provider_currency,
                 session_expires_at,request_snapshot,request_sha256,prepared_by)
                VALUES(@id,@offer,@n,'STRIPE',@key,100000,@cur,@exp,@snap,@sha,'staff-test')
                """;
            (string, object)[] Args(Guid id, int n, string? key = null, string cur = "php", string? snap = null, string? sha = null, TimeSpan? ttl = null)
            {
                var text = snap ?? Snapshot(n);
                return [("id", id), ("offer", OfferId), ("n", n), ("key", key ?? CustomQuotePayment.IdempotencyKey(OfferId, n)), ("cur", cur),
                    ("exp", QuoteBinding.WholeSeconds(DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromHours(2))).UtcDateTime), ("snap", text),
                    ("sha", sha ?? CustomQuotePayment.Sha256(text))];
            }

            await Refused("CURRENCY_MISMATCH", Insert, Args(Guid.NewGuid(), 1, cur: "usd"));
            await Refused("SNAPSHOT_NOT_BOUND", Insert, Args(Guid.NewGuid(), 1, snap: "{\"unbound\":true}"));
            await Refused("KEY_MISMATCH", Insert, Args(Guid.NewGuid(), 1, key: CustomQuotePayment.IdempotencyKey(OfferId, 2)));
            await Refused("ATTEMPT_NOT_SEQUENTIAL", Insert, Args(Guid.NewGuid(), 2));
            await Refused("custom_quote_payment_instructions_check", Insert, Args(Guid.NewGuid(), 1, sha: new string('0', 64)));   // snapshot hash
            await Refused("custom_quote_payment_instructions_check1", Insert, Args(Guid.NewGuid(), 1, ttl: TimeSpan.FromMinutes(10)));   // < 30 min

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
            await Refused("custom_quote_one_payment_link_per_intent", Event, ("i", first), ("e", "evt_5"), ("kind", "PAYMENT_LINKED"), ("pi", "pi_2"));

            foreach (var sql in new[] { "UPDATE commercial.custom_quote_payment_bindings SET checkout_session_id='x'",
                         "DELETE FROM commercial.custom_quote_payment_events", "TRUNCATE commercial.custom_quote_payment_instructions CASCADE" })
                await Refused("append-only", sql);

            // Rollback of stage 5 refuses while evidence exists, keeping it.
            await Refused("payment evidence exists", CustomQuotePayments.DownSql);
            await using var check = new NpgsqlConnection(target);
            await check.OpenAsync();
            await using var count = new NpgsqlCommand("SELECT count(*) FROM commercial.custom_quote_payment_instructions", check);
            Assert.Equal(2L, (long)(await count.ExecuteScalarAsync())!);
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
}
