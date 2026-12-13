using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// AGM-015 T02: the advertiser opportunity verification PREVIEW is read-only and non-authorizing. It reports the proposed
// criteria for an existing opportunity, never writes, never returns VERIFIED, and stays closed (own switch, review lane,
// and not on the public edge gate). Fictional identities and synthetic ids only.
public sealed class OpportunityAuthorityVerificationPreviewTests
{
    private const string Customer = "customer-fictional-subject";
    private const string Staff = "staff-fictional-subject";
    private static readonly string GoodDigest = new('a', 64);

    private sealed record Fixture(BlissDbContext Db, Guid Advertiser, Guid OtherAdvertiser, Guid Candidate, Guid Draft, Guid Synthetic,
        Guid Verified, Guid NoMarket, Guid OtherAdvertiserOpportunity);

    private static async Task<Fixture> Seed(bool consent = true)
    {
        var db = new BlissDbContext(new DbContextOptionsBuilder<BlissDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        db.Advertisers.AddRange(new Advertiser { Id = a, Name = "Fictional A", CountryCode = "PH", CreatedAt = DateTime.UtcNow },
            new Advertiser { Id = b, Name = "Fictional B", CountryCode = "PH", CreatedAt = DateTime.UtcNow });
        Guid Opp(Guid advertiser, string authority, string status, string? market, string name, string? external = null)
        {
            var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = advertiser, Name = name + " program", Status = status };
            var opportunity = new AdvertiserOpportunity { Id = Guid.NewGuid(), AdvertiserProgramId = program.Id, Name = name,
                MarketCountryCode = market, Status = status, AuthorityStatus = authority, ExternalOpportunityId = external };
            db.AdvertiserPrograms.Add(program); db.AdvertiserOpportunities.Add(opportunity);
            return opportunity.Id;
        }
        var candidate = Opp(a, "UNVERIFIED", "ACTIVE", "PH", "Candidate PH", "EXT-FICTIONAL-1");
        var draft = Opp(a, "UNVERIFIED", "DRAFT", null, "Customer draft");
        var synthetic = Opp(a, "SYNTHETIC_FIXTURE", "ACTIVE", "PH", "Synthetic PH");
        var verified = Opp(a, "VERIFIED", "ACTIVE", "PH", "Verified PH");
        var noMarket = Opp(a, "UNVERIFIED", "ACTIVE", null, "No market");
        var other = Opp(b, "UNVERIFIED", "ACTIVE", "PH", "Other advertiser PH");
        db.AdvertiserAccountMemberships.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = Customer, AdvertiserId = a,
            Status = consent ? "ACTIVE" : "REVOKED", CreatedAt = DateTime.UtcNow });
        db.AdvertiserRegistrationReceipts.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(),
            Subject = Customer, AdvertiserId = a, RequestSha256 = new string('b', 64),
            PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
            TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true,
            CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new Fixture(db, a, b, candidate, draft, synthetic, verified, noMarket, other);
    }

    private static string Result(OpportunityAuthorityVerification.Preview p, string id) => p.Checks.Single(c => c.Id == id).Result;

    [Fact]
    public async Task Complete_candidate_is_at_most_eligible_pending_policy_and_nothing_is_written()
    {
        var f = await Seed();
        var before = await f.Db.AdvertiserOpportunities.AsNoTracking().OrderBy(o => o.Id).Select(o => new { o.Id, o.AuthorityStatus, o.Status }).ToListAsync();
        var p = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Candidate, Staff,
            "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.NotNull(p);
        Assert.Equal(OpportunityAuthorityVerification.EligiblePendingPolicy, p!.Readiness);
        Assert.Equal("UNVERIFIED", p.CurrentAuthority);
        Assert.Equal("NONE", p.AuthorityChange);
        Assert.Equal("UNCHANGED", p.QuoteIssuance);
        Assert.DoesNotContain(p.Checks, c => c.Result == OpportunityAuthorityVerification.Fail);
        Assert.Equal(OpportunityAuthorityVerification.PolicyUndecided, Result(p, "SECOND_REVIEWER"));
        Assert.Equal(OpportunityAuthorityVerification.PolicyUndecided, Result(p, "REVOCATION_AND_EXPIRY"));
        Assert.Equal(OpportunityAuthorityVerification.Info, Result(p, "EXTERNAL_REFERENCE"));   // an identifier is never authority
        Assert.Contains("UNVERIFIED", p.Checks.Single(c => c.Id == "PROVENANCE_EVIDENCE").Detail);
        Assert.NotEmpty(p.MissingPolicyDecisions);

        // Read-only: nothing tracked, no authority or status changed, no audit event, quote, offer or link recorded.
        Assert.Empty(f.Db.ChangeTracker.Entries());
        var after = await f.Db.AdvertiserOpportunities.AsNoTracking().OrderBy(o => o.Id).Select(o => new { o.Id, o.AuthorityStatus, o.Status }).ToListAsync();
        Assert.Equal(before, after);
        Assert.Equal(0, await f.Db.WeddingPlannerAuditEvents.CountAsync());
        Assert.Equal(0, await f.Db.Quotes.CountAsync());
    }

    [Fact]
    public async Task Missing_provenance_is_incomplete_and_malformed_provenance_is_refused()
    {
        var f = await Seed();
        var missing = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Candidate, Staff, null, null, default);
        Assert.Equal(OpportunityAuthorityVerification.Incomplete, missing!.Readiness);
        Assert.Equal(OpportunityAuthorityVerification.NotProvided, Result(missing, "PROVENANCE_EVIDENCE"));
        foreach (var (kind, digest) in new (string?, string?)[]
                 {
                     ("SIGNED_INSERTION_ORDER", new string('A', 64)),     // uppercase hex
                     ("SIGNED_INSERTION_ORDER", new string('a', 63)),     // wrong length
                     ("SIGNED_INSERTION_ORDER", null),
                     ("SCREENSHOT", GoodDigest),                          // not a proposed kind
                     (null, GoodDigest)
                 })
        {
            var p = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Candidate, Staff, kind, digest, default);
            Assert.Equal(OpportunityAuthorityVerification.NotEligible, p!.Readiness);
            Assert.Equal(OpportunityAuthorityVerification.Fail, Result(p, "PROVENANCE_EVIDENCE"));
        }
    }

    [Fact]
    public async Task Customer_draft_synthetic_fixture_missing_market_and_already_verified_are_never_candidates()
    {
        var f = await Seed();
        var draft = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Draft, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.NotEligible, draft!.Readiness);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(draft, "SEPARATE_FROM_CUSTOMER_DRAFT"));
        var synthetic = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Synthetic, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.NotEligible, synthetic!.Readiness);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(synthetic, "AUTHORITY_CANDIDATE"));
        var noMarket = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.NoMarket, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(noMarket!, "MARKET_DECLARED"));
        var verified = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Verified, Staff, null, null, default);
        Assert.Equal(OpportunityAuthorityVerification.AlreadyVerified, verified!.Readiness);
        Assert.Equal("NONE", verified.AuthorityChange);
    }

    [Fact]
    public async Task Reviewer_must_be_independent_of_the_advertiser_and_consent_must_be_current()
    {
        var f = await Seed();
        var self = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Candidate, Customer, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(self!, "INDEPENDENT_REVIEWER"));
        Assert.Equal(OpportunityAuthorityVerification.NotEligible, self!.Readiness);
        var anonymous = await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.Candidate, " ", "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(anonymous!, "INDEPENDENT_REVIEWER"));

        var revoked = await Seed(consent: false);
        var p = await OpportunityAuthorityVerification.EvaluateAsync(revoked.Db, revoked.Advertiser, revoked.Candidate, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        Assert.Equal(OpportunityAuthorityVerification.Fail, Result(p!, "ADVERTISER_CONSENT_CURRENT"));
        Assert.Equal(OpportunityAuthorityVerification.NotEligible, p!.Readiness);
    }

    [Fact]
    public async Task Opportunity_of_another_advertiser_or_empty_scope_is_not_found()
    {
        var f = await Seed();
        Assert.Null(await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, f.OtherAdvertiserOpportunity, Staff, null, null, default));
        Assert.Null(await OpportunityAuthorityVerification.EvaluateAsync(f.Db, Guid.Empty, f.Candidate, Staff, null, null, default));
        Assert.Null(await OpportunityAuthorityVerification.EvaluateAsync(f.Db, f.Advertiser, Guid.Empty, Staff, null, null, default));
    }

    private static readonly BlissAuthenticationOptions Auth = new() { Enabled = true, SupabaseEnabled = true };

    private static IConfiguration Config(bool preview, bool lane)
    {
        var settings = new Dictionary<string, string?>
        {
            [CommercialReviewAccess.FlagKey] = lane ? "true" : "false",
            [CommercialReviewAccess.SubjectsKey + ":0"] = Staff
        };
        if (preview) settings[StaffOpportunityAuthorityVerificationController.PreviewFlagKey] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static ClaimsPrincipal User(string subject, string role, params (string Type, string Value)[] extra)
    {
        var claims = new List<Claim> { new("sub", subject), new(ClaimTypes.Role, role) };
        claims.AddRange(extra.Select(x => new Claim(x.Type, x.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "name", ClaimTypes.Role));
    }

    private static async Task<int> Call(Fixture f, IConfiguration config, ClaimsPrincipal user, Guid? opportunity = null)
    {
        var controller = new StaffOpportunityAuthorityVerificationController(f.Db, Auth, config)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
        var result = await controller.Preview(f.Advertiser, opportunity ?? f.Candidate, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        return ((IStatusCodeActionResult)result).StatusCode ?? 200;
    }

    [Fact]
    public async Task Controller_needs_its_own_switch_and_the_review_lane_and_refuses_customers()
    {
        var f = await Seed();
        var staff = User(Staff, "bliss.reviewer");
        Assert.Equal(403, await Call(f, Config(preview: false, lane: true), staff));            // default off
        Assert.Equal(403, await Call(f, Config(preview: true, lane: false), staff));            // lane closed
        Assert.Equal(403, await Call(f, Config(preview: true, lane: true), User("unlisted-staff", "bliss.operator")));
        Assert.Equal(403, await Call(f, Config(preview: true, lane: true), User(Staff, "bliss.advertiser")));
        Assert.Equal(403, await Call(f, Config(preview: true, lane: true), User(Staff, "bliss.operator", ("advertiser_id", f.Advertiser.ToString()))));
        Assert.Equal(200, await Call(f, Config(preview: true, lane: true), staff));
        Assert.Equal(404, await Call(f, Config(preview: true, lane: true), staff, f.OtherAdvertiserOpportunity));
        Assert.Equal("UNVERIFIED", (await f.Db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == f.Candidate)).AuthorityStatus);
    }

    [Fact]
    public void Preview_path_is_not_on_the_public_edge_gate_under_any_switch()
    {
        foreach (var method in new[] { "GET", "POST" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString("/api/internal/opportunity-authority-verification/preview"),
                creatorRegistrationEnabled: true, staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true,
                starterStripeWebhookEnabled: true, geminiMcpEnabled: true, economicsResearchStaffEnabled: true, commercialReviewStaffEnabled: true));
    }
}
