using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// Issue #891 stage 3: the composer derives every amount, currency, market, advertiser and approval from server records,
// reports missing evidence as information to request, and is default-off with issuance behind a second switch.
public sealed class CustomQuoteDeskTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 6, 0, 0, TimeSpan.Zero);

    internal static CustomQuoteDesk.DeskSnapshot Snapshot(Guid? quoteId = null, string status = "APPROVED", bool sameVersionApproval = true,
        Guid? advertiser = null, string marketCountry = "PH", string marketCurrency = "PHP", string versionCurrency = "PHP",
        string? profileVerification = "VERIFIED", bool evidenceCurrent = true, decimal amount = 10000.00m,
        string plan = "1111111111111111111111111111111111111111111111111111111111111111", int profileVersion = 3,
        string[]? eligibilityFailures = null, string approvalSource = StaffPlacementQuoteController.ReviewSource,
        string reviewer = "reviewer-subject", string requestedBy = "author-subject")
    {
        var version = Guid.Parse("11111111-1111-4111-8111-111111111111");
        return new CustomQuoteDesk.DeskSnapshot(quoteId ?? Guid.Parse("22222222-2222-4222-8222-222222222222"), status,
            StaffPlacementQuoteController.Source, version, versionCurrency, "author-subject",
            Guid.Parse("33333333-3333-4333-8333-333333333333"), "APPROVED", sameVersionApproval ? version : Guid.NewGuid(),
            approvalSource, reviewer, requestedBy,
            advertiser ?? Guid.Parse("44444444-4444-4444-8444-444444444444"), "PH",
            Guid.Parse("55555555-5555-4555-8555-555555555555"), marketCountry, marketCurrency, true,
            profileVerification is null ? null : Guid.Parse("66666666-6666-4666-8666-666666666666"), profileVerification,
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), profileVerification is null ? null : profileVersion,
            [new CustomQuoteDesk.DeskLine(Guid.Parse("77777777-7777-4777-8777-777777777777"), Guid.Parse("88888888-8888-4888-8888-888888888888"),
                "Creator placement", amount, versionCurrency, evidenceCurrent, plan)],
            eligibilityFailures ?? []);
    }

    internal static CustomQuoteDesk.DeskInput Input(int margin = 2000, bool taxVerified = true, int days = 14) =>
        new(margin, "PH", 1200, "BIR VAT 12% (staff-verified reference)", taxVerified, days);

    [Fact]
    public void Desk_and_issuance_are_off_unless_both_switches_are_set()
    {
        IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();
        Assert.False(CustomQuoteDesk.DeskEnabled(Config()));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config()));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.IssuanceEnabledKey, "true"))));
        Assert.True(CustomQuoteDesk.DeskEnabled(Config((CustomQuoteDesk.EnabledKey, "true"))));
        Assert.False(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.EnabledKey, "true"))));
        Assert.True(CustomQuoteDesk.IssuanceEnabled(Config((CustomQuoteDesk.EnabledKey, "true"), (CustomQuoteDesk.IssuanceEnabledKey, "true"))));

        Assert.Null(CustomQuoteDesk.BindingKey(Config()));
        Assert.Null(CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, "not base64!"))));
        Assert.Null(CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, Convert.ToBase64String(new byte[31])))));
        Assert.Equal(32, CustomQuoteDesk.BindingKey(Config((CustomQuoteDesk.BindingKeySetting, Convert.ToBase64String(new byte[32]))))!.Length);
    }

    [Theory]
    [InlineData("1234.50", "PHP", true, 123450)]
    [InlineData("1234.505", "PHP", false, 0)]
    [InlineData("1500", "JPY", true, 1500)]
    [InlineData("1500.5", "JPY", false, 0)]
    [InlineData("1.234", "KWD", true, 1234)]
    [InlineData("10.00", "XXX", false, 0)]
    [InlineData("0", "PHP", false, 0)]
    [InlineData("-5", "PHP", false, 0)]
    public void Stored_amounts_convert_to_minor_units_exactly_or_not_at_all(string amount, string currency, bool ok, long minor)
    {
        Assert.Equal(ok, CustomQuoteDesk.TryMinorUnits(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency, out var result));
        Assert.Equal(minor, result);
    }

    [Fact]
    public void Approved_verified_placement_composes_a_country_native_offer()
    {
        var c = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now);
        Assert.Empty(c.Missing);
        Assert.NotNull(c.Request);
        Assert.Equal((1_000_000L, 200_000L, 144_000L, 1_344_000L), (c.Computation!.SubtotalMinor!.Value, c.Computation.MarginMinor!.Value,
            c.Computation.TaxMinor!.Value, c.Computation.TotalMinor!.Value));
        Assert.Equal("PHP", c.Request!.CurrencyCode);
        Assert.Equal("AQ-222222222222-V1", c.Request.OrderReference);
        Assert.Equal(Now.AddDays(14), c.Computation.ExpiresAt);
        Assert.Matches("^[0-9a-f]{64}$", c.PreviewSha256);
        Assert.Contains("rate-recommendation:88888888-8888-4888-8888-888888888888", c.Request.Costs.Single().EvidenceReference);
        Assert.Contains("\"PROVENANCE\"", c.CostEvidenceJson);
    }

    [Fact]
    public void Missing_or_unverified_evidence_becomes_information_to_request()
    {
        string[] Missing(CustomQuoteDesk.DeskSnapshot s, CustomQuoteDesk.DeskInput? i = null) =>
            CustomQuoteDesk.Compose(s, i ?? Input(), 1, Now).Missing.ToArray();
        Assert.Contains("APPROVED_PLACEMENT_QUOTE_REQUIRED", Missing(Snapshot(status: "DRAFT")));
        Assert.Contains("APPROVED_PLACEMENT_QUOTE_REQUIRED", Missing(Snapshot(sameVersionApproval: false)));
        Assert.Contains("ADVERTISER_IDENTITY_REQUIRED", Missing(Snapshot(advertiser: Guid.Empty)));
        // A generic (non placement-desk) approval, or a same-person approval, never composes.
        Assert.Contains("PLACEMENT_APPROVAL_SOURCE_REQUIRED", Missing(Snapshot(approvalSource: "BLISS_GENERIC_APPROVAL")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: "author-subject")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: "requester-subject", requestedBy: "requester-subject")));
        Assert.Contains("INDEPENDENT_REVIEWER_REQUIRED", Missing(Snapshot(reviewer: " ")));
        Assert.Null(CustomQuoteDesk.Compose(Snapshot(approvalSource: "BLISS_GENERIC_APPROVAL", reviewer: "author-subject"), Input(), 1, Now).Request);
        Assert.Contains("MARKET_COUNTRY_MISMATCH", Missing(Snapshot(marketCountry: "RO", marketCurrency: "RON", versionCurrency: "RON")));
        Assert.Contains("MARKET_EVIDENCE_REQUIRED", Missing(Snapshot(profileVerification: null)));
        Assert.Contains("VERIFIED_MARKET_EVIDENCE_REQUIRED", Missing(Snapshot(profileVerification: "ESTIMATED")));
        Assert.Contains("LOCAL_CURRENCY_REQUIRED", Missing(Snapshot(versionCurrency: "USD")));
        Assert.Contains("VERIFIED_COST_EVIDENCE_REQUIRED:0", Missing(Snapshot(evidenceCurrent: false)));
        Assert.Contains("COST_AMOUNT_NOT_EXACT_MINOR_UNITS:0", Missing(Snapshot(amount: 10.005m)));
        Assert.Contains("TAX_BASIS_STAFF_VERIFICATION_REQUIRED", Missing(Snapshot(), Input(taxVerified: false)));
        foreach (var failure in new[] { "PLACEMENT_SINGLE_LINE_REQUIRED", "CURRENT_APPROVED_MATCH_REQUIRED", "PLAN_EVIDENCE_CHANGED",
                     "OPPORTUNITY_MARKET_REQUIRED", "INVENTORY_UNAVAILABLE", "QUOTED_AMOUNT_NOT_RECOMMENDATION" })
            Assert.Contains("CURRENT_PLACEMENT_ELIGIBILITY_REQUIRED:" + failure, Missing(Snapshot(eligibilityFailures: [failure])));
        Assert.Contains("VALIDITY_PERIOD_REQUIRED", Missing(Snapshot(), Input(days: 31)));
        Assert.Contains("STAFF_MARGIN_DECISION_REQUIRED", Missing(Snapshot(), Input(margin: 10_001)));
        Assert.Null(CustomQuoteDesk.Compose(Snapshot(status: "DRAFT"), Input(), 1, Now).Request);
    }

    [Fact]
    public void Preview_digest_binds_the_reviewed_terms_but_not_the_clock()
    {
        var a = CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now).PreviewSha256;
        Assert.Equal(a, CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now.AddMinutes(7)).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(margin: 2100), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(days: 15), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(), Input(), 2, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(amount: 10000.01m), Input(), 1, Now).PreviewSha256);
        // Mutable evidence: a changed recommendation (plan digest) or a new market profile version changes the preview.
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(plan: new string('2', 64)), Input(), 1, Now).PreviewSha256);
        Assert.NotEqual(a, CustomQuoteDesk.Compose(Snapshot(profileVersion: 4), Input(), 1, Now).PreviewSha256);
    }

    [Fact]
    public void Input_digest_is_stored_with_the_offer_and_tracks_every_typed_field()
    {
        var quote = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var a = CustomQuoteDesk.InputSha256(quote, Input());
        Assert.Equal(a, CustomQuoteDesk.InputSha256(quote, Input()));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(margin: 2001)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(days: 13)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(quote, Input(taxVerified: false)));
        Assert.NotEqual(a, CustomQuoteDesk.InputSha256(Guid.NewGuid(), Input()));
        Assert.Contains("\"inputSha256\":\"" + a + "\"", CustomQuoteDesk.Compose(Snapshot(), Input(), 1, Now).CostEvidenceJson);
    }

    [Fact]
    public void Requests_carry_no_client_amount_currency_identity_or_timestamp()
    {
        foreach (var type in new[] { typeof(StaffCustomQuoteDeskController.PreviewRequest), typeof(StaffCustomQuoteDeskController.IssueRequest) })
        {
            var names = type.GetProperties().Select(p => p.Name).ToArray();
            Assert.DoesNotContain(names, n => n.Contains("Amount") || n.Contains("Minor") || n.Contains("Price") || n.Contains("Currency")
                || n.Contains("Advertiser") || n.Contains("Market") || n.EndsWith("At", StringComparison.Ordinal) || n.Contains("Budget"));
        }
    }
}
