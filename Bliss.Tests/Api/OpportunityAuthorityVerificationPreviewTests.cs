using System.Reflection;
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
using V = Bliss.Api.Operations.OpportunityAuthorityVerification;

namespace Bliss.Tests.Api;

// AGM-015 T02: the advertiser opportunity verification PREVIEW is read-only and non-authorizing. It never claims
// eligibility, never writes, labels baseline consent, digest format and membership checks for what they are, and stays
// closed (own switch, review lane, not on the public edge gate). Case ids refer to Factory's synthetic vectors (AP-xx).
// The in-memory provider has no transaction, so every result here is also BLOCKED on COHERENT_SNAPSHOT; the PostgreSQL
// tests (OpportunityAuthorityVerificationPostgresTests) cover the coherent path. Fictional identities, synthetic ids.
public sealed class OpportunityAuthorityVerificationPreviewTests
{
    internal const string Customer = "customer-fictional-subject";
    internal const string Staff = "staff-fictional-subject";
    internal static readonly string GoodDigest = new('a', 64);

    internal sealed record Fixture(Guid Advertiser, Guid OtherAdvertiser, Guid Candidate, Guid ReservedDraft, Guid InactiveDraft,
        Guid Synthetic, Guid Verified, Guid NoMarket, Guid OtherAdvertiserOpportunity);

    internal static async Task<Fixture> Seed(BlissDbContext db, bool consent = true)
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        db.Advertisers.AddRange(new Advertiser { Id = a, Name = "Fictional A", CountryCode = "PH", CreatedAt = DateTime.UtcNow },
            new Advertiser { Id = b, Name = "Fictional B", CountryCode = "PH", CreatedAt = DateTime.UtcNow });
        Guid Opp(Guid advertiser, string authority, string status, string? market, string name, string? externalProgram = null, string? external = null)
        {
            var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = advertiser, Name = name + " program", Status = status,
                ExternalProgramId = externalProgram };
            var opportunity = new AdvertiserOpportunity { Id = Guid.NewGuid(), AdvertiserProgramId = program.Id, Name = name,
                MarketCountryCode = market, Status = status, AuthorityStatus = authority, ExternalOpportunityId = external };
            db.AdvertiserPrograms.Add(program); db.AdvertiserOpportunities.Add(opportunity);
            return opportunity.Id;
        }
        var candidate = Opp(a, "UNVERIFIED", "ACTIVE", "PH", "Candidate PH", external: "EXT-FICTIONAL-1");
        // A reserved draft program that is (wrongly) ACTIVE: status alone must not pass it as separate from the draft.
        var reserved = Opp(a, "UNVERIFIED", "ACTIVE", "PH", "Reserved draft marker", externalProgram: V.DraftProgramMarker);
        var inactive = Opp(a, "UNVERIFIED", "DRAFT", null, "Customer draft", externalProgram: V.DraftProgramMarker);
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
        return new Fixture(a, b, candidate, reserved, inactive, synthetic, verified, noMarket, other);
    }

    private static BlissDbContext Memory() =>
        new(new DbContextOptionsBuilder<BlissDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    internal static string Result(V.Preview p, string id) => p.Checks.Single(c => c.Id == id).Result;

    // Requirements that no input can satisfy today: they keep every outcome short of eligibility (AP-01, AP-05/06, AP-11/12, AP-31).
    internal static void AssertNeverEligible(V.Preview p)
    {
        Assert.NotEqual("VERIFIED", p.Readiness);
        Assert.Contains(p.Readiness, new[] { V.Blocked, V.Incomplete, V.NotEstablished });
        Assert.Equal("NONE", p.AuthorityChange);
        Assert.Equal("UNCHANGED", p.QuoteIssuance);
        Assert.StartsWith("NOT_EVALUATED", p.DownstreamReadiness);    // creator / match / rate kept separate
        Assert.Equal(V.NotEstablishedResult, Result(p, "COMMERCIAL_SCOPE_CONSENT"));
        Assert.Equal(V.NotEstablishedResult, Result(p, "PROVENANCE_EVIDENCE"));
        Assert.Equal(V.NotEstablishedResult, Result(p, "INDEPENDENT_EVIDENCE_REVIEW"));
        Assert.Equal(V.NotEstablishedResult, Result(p, "REVOCATION_HONOURED_BY_READERS"));
        Assert.Equal(V.PolicyUndecided, Result(p, "SECOND_REVIEWER"));
        Assert.Equal(V.PolicyUndecided, Result(p, "FRESHNESS_AND_EXPIRY"));
        Assert.Equal(V.Info, Result(p, "EXTERNAL_REFERENCE"));
        Assert.NotEmpty(p.MissingPolicyDecisions);
    }

    [Fact]
    public void Readiness_has_no_eligible_outcome_for_any_combination()
    {
        var all = new[] { V.Pass, V.Fail, V.NotProvided, V.Unavailable, V.NotEstablishedResult, V.PolicyUndecided, V.Info };
        foreach (var a in all) foreach (var b in all)
        {
            var r = V.ReadinessOf([new("x", a, ""), new("y", b, "")]);
            Assert.Contains(r, new[] { V.Blocked, V.Incomplete, V.NotEstablished });
        }
        Assert.Equal(V.NotEstablished, V.ReadinessOf([new("x", V.Pass, "")]));   // even all-pass is not established
        Assert.Equal(V.Blocked, V.ReadinessOf([new("x", V.Pass, ""), new("y", V.Unavailable, "")]));
        // Blockers decide first: an already verified record with an unavailable snapshot is BLOCKED, never a verified outcome.
        Assert.Equal(V.Blocked, V.ReadinessOf([new("AUTHORITY_CANDIDATE", V.Fail, ""), new("COHERENT_SNAPSHOT", V.Unavailable, "")]));
        Assert.Equal(V.Blocked, V.ReadinessOf([new("COHERENT_SNAPSHOT", V.Unavailable, ""), new("x", V.NotProvided, "")]));
    }

    [Fact]
    public async Task Without_a_coherent_snapshot_the_preview_is_blocked_and_labels_each_check_for_what_it_is()
    {
        await using var db = Memory();
        var f = await Seed(db);
        var p = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default))!;
        AssertNeverEligible(p);
        Assert.Equal("NON_TRANSACTIONAL", p.Snapshot);                         // AP-34: never presented as current
        Assert.Equal(V.Unavailable, Result(p, "COHERENT_SNAPSHOT"));
        Assert.Equal(V.Unavailable, Result(p, "NO_CUSTOMER_DRAFT_LINEAGE"));   // cannot be checked here: fails closed
        Assert.Equal(V.Blocked, p.Readiness);
        Assert.Equal(V.Pass, Result(p, "BASELINE_ACCOUNT_CONSENT"));
        Assert.Contains("NOT commercial authorization", p.Checks.Single(c => c.Id == "BASELINE_ACCOUNT_CONSENT").Detail);
        Assert.Equal(V.Pass, Result(p, "PROVENANCE_REFERENCE_FORMAT"));
        Assert.Contains("Format only", p.Checks.Single(c => c.Id == "PROVENANCE_REFERENCE_FORMAT").Detail);
        Assert.Equal(V.Pass, Result(p, "REVIEWER_MEMBERSHIP_CONFLICT"));
        Assert.Contains("Not proof of independent evidence review", p.Checks.Single(c => c.Id == "REVIEWER_MEMBERSHIP_CONFLICT").Detail);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(0, await db.WeddingPlannerAuditEvents.CountAsync());
        Assert.Equal("UNVERIFIED", (await db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == f.Candidate)).AuthorityStatus);
    }

    [Fact]
    public async Task Provenance_reference_format_missing_or_malformed()
    {
        await using var db = Memory();
        var f = await Seed(db);
        var missing = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, Staff, null, null, default))!;
        Assert.Equal(V.NotProvided, Result(missing, "PROVENANCE_REFERENCE_FORMAT"));
        foreach (var (kind, digest) in new (string?, string?)[]
                 {
                     ("SIGNED_INSERTION_ORDER", new string('A', 64)), ("SIGNED_INSERTION_ORDER", new string('a', 63)),
                     ("SIGNED_INSERTION_ORDER", null), ("SCREENSHOT", GoodDigest), (null, GoodDigest)
                 })
        {
            var p = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, Staff, kind, digest, default))!;
            Assert.Equal(V.Fail, Result(p, "PROVENANCE_REFERENCE_FORMAT"));
            Assert.Equal(V.NotEstablishedResult, Result(p, "PROVENANCE_EVIDENCE"));   // AP-12: never evidence
            Assert.Equal(V.Blocked, p.Readiness);
        }
    }

    [Fact]
    public async Task Reserved_draft_program_inactive_synthetic_missing_market_and_verified_are_rejected()
    {
        await using var db = Memory();
        var f = await Seed(db);
        // AP-18: ACTIVE status alone does not pass the reserved customer draft identity.
        var reserved = (await V.EvaluateAsync(db, f.Advertiser, f.ReservedDraft, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default))!;
        Assert.Equal(V.Fail, Result(reserved, "NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM"));
        Assert.Equal(V.Pass, Result(reserved, "ACTIVE_COMMERCIAL_STATUS"));
        Assert.Equal(V.Blocked, reserved.Readiness);
        var inactive = (await V.EvaluateAsync(db, f.Advertiser, f.InactiveDraft, Staff, null, null, default))!;   // AP-21
        Assert.Equal(V.Fail, Result(inactive, "ACTIVE_COMMERCIAL_STATUS"));
        Assert.Equal(V.Fail, Result(inactive, "NOT_RESERVED_CUSTOMER_DRAFT_PROGRAM"));
        var synthetic = (await V.EvaluateAsync(db, f.Advertiser, f.Synthetic, Staff, null, null, default))!;
        Assert.Equal(V.Fail, Result(synthetic, "AUTHORITY_CANDIDATE"));
        Assert.Equal(V.Fail, Result((await V.EvaluateAsync(db, f.Advertiser, f.NoMarket, Staff, null, null, default))!, "MARKET_DECLARED"));
        var verified = (await V.EvaluateAsync(db, f.Advertiser, f.Verified, Staff, null, null, default))!;
        Assert.Equal(V.Blocked, verified.Readiness);                       // stored status never decides readiness
        Assert.Equal("VERIFIED", verified.StoredAuthorityStatus);
        Assert.Equal(V.Fail, Result(verified, "AUTHORITY_CANDIDATE"));
        AssertNeverEligible(verified);
    }

    [Fact]
    public async Task Reviewer_conflict_missing_reviewer_revoked_consent_and_multiple_blockers()
    {
        await using var db = Memory();
        var f = await Seed(db);
        var self = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, Customer, "SIGNED_INSERTION_ORDER", GoodDigest, default))!;   // AP-15
        Assert.Equal(V.Fail, Result(self, "REVIEWER_MEMBERSHIP_CONFLICT"));
        var none = (await V.EvaluateAsync(db, f.Advertiser, f.Candidate, " ", "SIGNED_INSERTION_ORDER", GoodDigest, default))!;       // AP-16
        Assert.Equal(V.Fail, Result(none, "REVIEWER_MEMBERSHIP_CONFLICT"));

        await using var revokedDb = Memory();
        var r = await Seed(revokedDb, consent: false);
        var revoked = (await V.EvaluateAsync(revokedDb, r.Advertiser, r.Candidate, Staff, "SIGNED_INSERTION_ORDER", GoodDigest, default))!;  // AP-04/07
        Assert.Equal(V.Fail, Result(revoked, "BASELINE_ACCOUNT_CONSENT"));
        // AP-36: several blockers at once; a passing field never overrides another blocker.
        var many = (await V.EvaluateAsync(revokedDb, r.Advertiser, r.Candidate, Customer, "SCREENSHOT", GoodDigest, default))!;
        Assert.Equal(V.Blocked, many.Readiness);
        Assert.True(many.Checks.Count(c => c.Result == V.Fail) >= 3);
        AssertNeverEligible(many);
    }

    [Fact]
    public async Task Opportunity_of_another_advertiser_or_empty_scope_is_not_found()
    {
        await using var db = Memory();
        var f = await Seed(db);
        Assert.Null(await V.EvaluateAsync(db, f.Advertiser, f.OtherAdvertiserOpportunity, Staff, null, null, default));   // AP-19
        Assert.Null(await V.EvaluateAsync(db, Guid.Empty, f.Candidate, Staff, null, null, default));
        Assert.Null(await V.EvaluateAsync(db, f.Advertiser, Guid.Empty, Staff, null, null, default));
    }

    internal static readonly BlissAuthenticationOptions Auth = new() { Enabled = true, SupabaseEnabled = true };

    internal static IConfiguration Config(bool preview, bool lane)
    {
        var settings = new Dictionary<string, string?>
        {
            [CommercialReviewAccess.FlagKey] = lane ? "true" : "false",
            [CommercialReviewAccess.SubjectsKey + ":0"] = Staff
        };
        if (preview) settings[StaffOpportunityAuthorityVerificationController.PreviewFlagKey] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    internal static ClaimsPrincipal User(string subject, string role, params (string Type, string Value)[] extra)
    {
        var claims = new List<Claim> { new("sub", subject), new(ClaimTypes.Role, role) };
        claims.AddRange(extra.Select(x => new Claim(x.Type, x.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "name", ClaimTypes.Role));
    }

    internal static async Task<(int Status, object? Value)> Call(BlissDbContext db, IConfiguration config, ClaimsPrincipal user, Guid advertiser, Guid opportunity)
    {
        var controller = new StaffOpportunityAuthorityVerificationController(db, Auth, config)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
        var result = await controller.Preview(advertiser, opportunity, "SIGNED_INSERTION_ORDER", GoodDigest, default);
        return (((IStatusCodeActionResult)result).StatusCode ?? 200, (result as ObjectResult)?.Value);
    }

    [Fact]
    public async Task Controller_needs_its_own_switch_and_the_review_lane_and_refuses_customers()
    {
        await using var db = Memory();
        var f = await Seed(db);
        var staff = User(Staff, "bliss.reviewer");
        Assert.Equal(403, (await Call(db, Config(preview: false, lane: true), staff, f.Advertiser, f.Candidate)).Status);   // default off
        Assert.Equal(403, (await Call(db, Config(preview: true, lane: false), staff, f.Advertiser, f.Candidate)).Status);   // lane closed
        Assert.Equal(403, (await Call(db, Config(true, true), new ClaimsPrincipal(new ClaimsIdentity()), f.Advertiser, f.Candidate)).Status);  // AP-02
        Assert.Equal(403, (await Call(db, Config(true, true), User("unlisted-staff", "bliss.operator"), f.Advertiser, f.Candidate)).Status);
        Assert.Equal(403, (await Call(db, Config(true, true), User(Staff, "bliss.advertiser"), f.Advertiser, f.Candidate)).Status);   // AP-03
        Assert.Equal(403, (await Call(db, Config(true, true), User(Staff, "bliss.operator", ("advertiser_id", f.Advertiser.ToString())), f.Advertiser, f.Candidate)).Status);
        var ok = await Call(db, Config(true, true), staff, f.Advertiser, f.Candidate);
        Assert.Equal(200, ok.Status);
        AssertNeverEligible(Assert.IsType<V.Preview>(ok.Value));
        Assert.Equal(404, (await Call(db, Config(true, true), staff, f.Advertiser, f.OtherAdvertiserOpportunity)).Status);   // AP-19
        Assert.Equal("UNVERIFIED", (await db.AdvertiserOpportunities.AsNoTracking().SingleAsync(o => o.Id == f.Candidate)).AuthorityStatus);
    }

    [Fact]
    public void Only_a_read_only_GET_exists_and_no_request_field_can_carry_authority_or_actions()
    {
        // AP-37/38: the only action is a GET with exactly these inputs; extra query fields such as authorityStatus,
        // approved, issueQuote, installSchema, fetchPaidProvider or releaseStop are not bound and cannot act.
        var actions = typeof(StaffOpportunityAuthorityVerificationController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var action = Assert.Single(actions);
        Assert.NotNull(action.GetCustomAttribute<HttpGetAttribute>());
        Assert.Equal(new[] { "advertiserId", "opportunityId", "provenanceKind", "provenanceSha256", "ct" }, action.GetParameters().Select(p => p.Name).ToArray());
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
