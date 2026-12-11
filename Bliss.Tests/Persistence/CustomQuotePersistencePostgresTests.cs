using System.Net;
using Bliss.Infrastructure.Migrations;
using Npgsql;

namespace Bliss.Tests.Persistence;

// Issue #891 stage 2, real PostgreSQL behaviour of the custom-quote evidence schema in a throwaway database on the
// loopback CI fixture: customer and digest binding, validity, version currency, issue/acceptance serialization,
// append-only (UPDATE, DELETE, TRUNCATE), exact and unique settlement, hold-to-matched, and the scoped rollback.
// Synthetic identifiers only; never a hosted database.
public sealed class CustomQuotePersistencePostgresTests
{
    private static readonly Guid AdvertiserA = Guid.Parse("30000000-0000-4000-8000-00000000000a");
    private static readonly Guid AdvertiserB = Guid.Parse("30000000-0000-4000-8000-00000000000b");

    private static void RequireDisposableFixture(NpgsqlConnectionStringBuilder builder)
    {
        var loopback = string.Equals(builder.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(builder.Host, out var address) && IPAddress.IsLoopback(address);
        if (!loopback || builder.Database is not ("campaign_test" or "bliss_ci"))
            throw new InvalidOperationException("Custom quote persistence tests require a loopback campaign_test or bliss_ci fixture.");
    }

    private static string Digest(char c) => new(c, 64);

    private static string Offer(Guid id, Guid quote, int version, Guid advertiser, string digest, string key, string validity = "now()-interval '1 hour', now()+interval '1 day'") =>
        "INSERT INTO commercial.custom_quote_offers(id,quote_id,version_number,advertiser_id,order_reference,market_country,market_profile_id,currency_code," +
        "subtotal_minor,margin_basis_points,margin_minor,tax_jurisdiction,tax_basis_points,tax_source_reference,tax_minor,amount_minor,cost_evidence," +
        "issued_at,expires_at,binding_digest,issued_by_subject,approval_decision_id,idempotency_key) " +
        $"SELECT '{id}','{quote}',{version},'{advertiser}','ORD-TEST','PH',gen_random_uuid(),'PHP',10000,2000,2000,'PH',1200,'synthetic-tax-ref',1440,13440," +
        $"'[{{\"line\":\"production\"}}]',date_trunc('second',v.i),date_trunc('second',v.e),'{digest}','staff-test',gen_random_uuid(),'{key}' FROM (SELECT {validity}) AS v(i,e)";

    private static string Accept(Guid offer, Guid advertiser, string digest, string key, string acceptedAt = "clock_timestamp()") =>
        "INSERT INTO commercial.custom_quote_acceptances(offer_id,advertiser_id,accepted_by_subject,presented_digest,idempotency_key,accepted_at) " +
        $"VALUES('{offer}','{advertiser}','advertiser-test','{digest}','{key}',{acceptedAt})";

    private static string Receipt(Guid offer, string evt, string receipt, string outcome, string? payment, long amount = 13440, string paidAt = "now()") =>
        "INSERT INTO commercial.custom_quote_receipt_outcomes(id,offer_id,provider,provider_event_id,receipt_id,outcome,provider_payment_reference," +
        "amount_minor,currency_code,provider_paid_at,live_mode,observed_at) " +
        $"VALUES(gen_random_uuid(),'{offer}','STRIPE','{evt}','{receipt}','{outcome}',{(payment is null ? "NULL" : "'" + payment + "'")}," +
        $"{amount},'PHP',{(payment is null ? "NULL" : paidAt)},true,now())";

    [CampaignAuthorityPostgresFact]
    public async Task Quote_evidence_is_bound_serialized_append_only_and_rolls_back_only_its_own_objects()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_" + Guid.NewGuid().ToString("N");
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
            async Task<int> Exec(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return await cmd.ExecuteNonQueryAsync();
            }
            async Task<long> Count(string sql)
            {
                await using var c = new NpgsqlConnection(target);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, c);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            async Task Refused(string sql, string code) =>
                Assert.Contains(code, (await Assert.ThrowsAsync<PostgresException>(() => Exec(sql))).MessageText);

            await Exec(CustomQuotePersistence.UpSql);
            // Exclusive schema ownership: a second application refuses instead of adopting an existing schema.
            Assert.Equal(PostgresErrorCodes.DuplicateSchema, (await Assert.ThrowsAsync<PostgresException>(() => Exec(CustomQuotePersistence.UpSql))).SqlState);

            Guid quote = Guid.NewGuid(), v1 = Guid.NewGuid(), v2 = Guid.NewGuid();
            await Refused(Offer(v1, quote, 2, AdvertiserA, Digest('a'), "k0"), "QUOTE_VERSION_NOT_SEQUENTIAL");
            await Exec(Offer(v1, quote, 1, AdvertiserA, Digest('a'), "k1"));
            await Refused(Offer(v2, quote, 2, AdvertiserB, Digest('b'), "k2"), "QUOTE_ADVERTISER_CHANGED");
            // Amount must equal subtotal + margin + tax; validity at most 30 days.
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Exec(Offer(Guid.NewGuid(), Guid.NewGuid(), 1, AdvertiserA, Digest('9'), "k9").Replace(",13440,", ",13441,")))).SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Exec(Offer(Guid.NewGuid(), Guid.NewGuid(), 1, AdvertiserA, Digest('8'), "k8", "now(), now()+interval '31 days'")))).SqlState);

            await Refused(Accept(v1, AdvertiserB, Digest('a'), "a1"), "QUOTE_ACCEPTANCE_WRONG_CUSTOMER");
            await Refused(Accept(v1, AdvertiserA, Digest('c'), "a1"), "QUOTE_ACCEPTANCE_TAMPERED");
            await Refused(Accept(v1, AdvertiserA, Digest('a'), "a1", "now()+interval '2 days'"), "QUOTE_ACCEPTANCE_OUTSIDE_VALIDITY");
            await Exec(Offer(v2, quote, 2, AdvertiserA, Digest('b'), "k2"));
            await Refused(Accept(v1, AdvertiserA, Digest('a'), "a1"), "QUOTE_ACCEPTANCE_NOT_CURRENT_VERSION");
            await Exec(Accept(v2, AdvertiserA, Digest('b'), "a2"));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Exec(Accept(v2, AdvertiserA, Digest('b'), "a3")))).SqlState);
            await Refused(Offer(Guid.NewGuid(), quote, 3, AdvertiserA, Digest('d'), "k3"), "QUOTE_ALREADY_ACCEPTED");

            // Issue/acceptance race: an open issuance of v2 holds the quote lock; acceptance of v1 waits, then refuses.
            Guid raceQuote = Guid.NewGuid(), raceV1 = Guid.NewGuid();
            await Exec(Offer(raceV1, raceQuote, 1, AdvertiserA, Digest('e'), "r1"));
            await using (var issuer = new NpgsqlConnection(target))
            {
                await issuer.OpenAsync();
                await using var tx = await issuer.BeginTransactionAsync();
                await using (var issue = new NpgsqlCommand(Offer(Guid.NewGuid(), raceQuote, 2, AdvertiserA, Digest('f'), "r2"), issuer, tx))
                    await issue.ExecuteNonQueryAsync();
                var acceptance = Exec(Accept(raceV1, AdvertiserA, Digest('e'), "ra"));
                await Task.Delay(750);
                Assert.False(acceptance.IsCompleted, "acceptance must wait for the concurrent issuance of the same quote");
                await tx.CommitAsync();
                Assert.Contains("QUOTE_ACCEPTANCE_NOT_CURRENT_VERSION", (await Assert.ThrowsAsync<PostgresException>(() => acceptance)).MessageText);
            }

            // Asynchronous payment: a NOT_PAID hold is followed by a MATCHED observation of the same receipt.
            await Exec(Receipt(v2, "evt_1", "cs_1", "NOT_PAID", null));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Exec(Receipt(v2, "evt_1", "cs_1", "MATCHED", "pi_1")))).SqlState);
            await Refused(Receipt(v2, "evt_2", "cs_1", "MATCHED", "pi_1", amount: 13439), "QUOTE_SETTLEMENT_NOT_EXACT");
            await Refused(Receipt(v2, "evt_2", "cs_1", "MATCHED", "pi_1", paidAt: "now()+interval '2 days'"), "QUOTE_SETTLEMENT_NOT_EXACT");
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
                Exec(Receipt(v2, "evt_2", "cs_1", "MATCHED", "pi_1").Replace(",true,now())", ",false,now())")))).SqlState);
            await Exec(Receipt(v2, "evt_2", "cs_1", "MATCHED", "pi_1"));
            // One settlement per offer, per provider payment and per provider receipt.
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Exec(Receipt(v2, "evt_3", "cs_2", "MATCHED", "pi_2")))).SqlState);
            Guid other = Guid.NewGuid(), otherV1 = Guid.NewGuid();
            await Exec(Offer(otherV1, other, 1, AdvertiserB, Digest('7'), "o1"));
            await Exec(Accept(otherV1, AdvertiserB, Digest('7'), "oa"));
            var paymentReuse = await Assert.ThrowsAsync<PostgresException>(() => Exec(Receipt(otherV1, "evt_4", "cs_9", "MATCHED", "pi_1")));
            Assert.Equal("custom_quote_one_settlement_per_payment", paymentReuse.ConstraintName);
            var receiptReuse = await Assert.ThrowsAsync<PostgresException>(() => Exec(Receipt(otherV1, "evt_5", "cs_1", "MATCHED", "pi_9")));
            Assert.Equal("custom_quote_one_settlement_per_receipt", receiptReuse.ConstraintName);
            Assert.Equal(1, await Count("SELECT settled_orders FROM commercial.custom_quote_settled_by_currency WHERE currency_code='PHP'"));

            // Append-only: no UPDATE, DELETE or TRUNCATE on any evidence table, including TRUNCATE ... CASCADE.
            foreach (var statement in new[]
            {
                "UPDATE commercial.custom_quote_offers SET amount_minor=1", "DELETE FROM commercial.custom_quote_offers",
                "UPDATE commercial.custom_quote_acceptances SET idempotency_key='x'", "DELETE FROM commercial.custom_quote_acceptances",
                "UPDATE commercial.custom_quote_receipt_outcomes SET outcome='NOT_PAID'", "DELETE FROM commercial.custom_quote_receipt_outcomes",
                "TRUNCATE commercial.custom_quote_receipt_outcomes", "TRUNCATE commercial.custom_quote_acceptances CASCADE",
                "TRUNCATE commercial.custom_quote_offers CASCADE",
            })
                await Refused(statement, "append-only");

            // Rollback refuses while evidence exists and keeps it.
            await Refused(CustomQuotePersistence.DownSql, "reviewed remediation is required");
            Assert.Equal(5, await Count("SELECT count(*) FROM commercial.custom_quote_offers"));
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

    [CampaignAuthorityPostgresFact]
    public async Task Empty_rollback_drops_only_owned_objects_and_preserves_unrelated_ones()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var builder = new NpgsqlConnectionStringBuilder(connection);
        RequireDisposableFixture(builder);
        var database = "custom_quote_down_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        builder.Database = database;
        try
        {
            await using var c = new NpgsqlConnection(builder.ConnectionString);
            await c.OpenAsync();
            async Task Exec(string sql) { await using var cmd = new NpgsqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
            async Task<string?> Scalar(string sql) { await using var cmd = new NpgsqlCommand(sql, c); return (await cmd.ExecuteScalarAsync())?.ToString(); }

            // Clean cycle: empty rollback removes the schema, and the migration applies again.
            await Exec(CustomQuotePersistence.UpSql);
            await Exec(CustomQuotePersistence.DownSql);
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_namespace WHERE nspname='commercial'"));
            await Exec(CustomQuotePersistence.UpSql);

            // An unrelated object depending on an owned table makes the whole rollback fail; nothing is dropped.
            await Exec("CREATE VIEW public.unrelated_offer_ids AS SELECT id FROM commercial.custom_quote_offers");
            Assert.Equal(PostgresErrorCodes.DependentObjectsStillExist,
                (await Assert.ThrowsAsync<PostgresException>(() => Exec(CustomQuotePersistence.DownSql))).SqlState);
            Assert.Equal("3", await Scalar("SELECT count(*) FROM pg_class WHERE relnamespace='commercial'::regnamespace AND relkind='r'"));
            await Exec("DROP VIEW public.unrelated_offer_ids");

            // An unrelated object inside the schema is kept, and so is the schema; only owned objects are removed.
            await Exec("CREATE TABLE commercial.unrelated_note(x int)");
            await Exec(CustomQuotePersistence.DownSql);
            Assert.Equal("unrelated_note", await Scalar("SELECT string_agg(relname,',') FROM pg_class WHERE relnamespace='commercial'::regnamespace"));
            Assert.Equal("0", await Scalar("SELECT count(*) FROM pg_proc WHERE pronamespace='commercial'::regnamespace"));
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
