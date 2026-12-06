using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.CreativeAcademy;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 5: evidence-backed correction plans from recorded ACA-6 QA, separation-of-duties evidence and the
// learning tally. Provider-free: nothing here reserves, dispatches or authorizes a paid generation.
public sealed class PaidStarterCorrectionPlanTests
{
    private static readonly Guid Run = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private const string Art = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static PaidStarterArtworkReview.Judgment J(string decision, string[]? codes, string geo = "PASS", string parity = "PASS", bool critical = false) =>
        new(decision, "PASS", parity, "PASS", geo, critical, "Recorded staff rationale.", codes);
    private static PaidStarterArtworkReview.Evidence E(PaidStarterArtworkReview.Judgment j, Guid? run = null) =>
        new(run ?? Run, "static_or_carousel_creative_1", Art, j);

    [Fact]
    public void Every_rejection_code_and_gate_has_one_fixed_code_owned_line()
    {
        Assert.Equal(ReferenceLibrary.DoNotProduce.Order(StringComparer.Ordinal), PaidStarterCorrectionPlan.CodeLines.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "CUSTOMIZATION", "GEOGRAPHIC_AUTHENTICITY", "ORIGINALITY", "QUALITY_PARITY" }, PaidStarterCorrectionPlan.GateLines.Keys.Order(StringComparer.Ordinal));
        Assert.All(PaidStarterCorrectionPlan.CodeLines.Values.Concat(PaidStarterCorrectionPlan.GateLines.Values),
            l => Assert.True(l.Length is > 10 and < 200 && !l.Any(char.IsControl)));
    }

    [Fact]
    public void A_rejection_yields_a_deterministic_held_plan_from_recorded_reasons_only()
    {
        var review = PaidStarterArtworkReview.Id(Run);
        Assert.Null(PaidStarterCorrectionPlan.For(E(J("PASS", null)), review));
        Assert.Null(PaidStarterCorrectionPlan.For(null, review));
        var plan = PaidStarterCorrectionPlan.For(E(J("REVISE", ["WEAK_CONTRAST", "FLAT_LIGHTING"], geo: "FAIL")), review)!;
        // Taxonomy order regardless of recording order; geography gate adds its fixed line.
        Assert.Equal(new[] { "FLAT_LIGHTING", "WEAK_CONTRAST" }, plan.RejectionCodes);
        Assert.Equal(new[] { "GEOGRAPHIC_AUTHENTICITY" }, plan.FailedGates);
        Assert.Equal(new[] { PaidStarterCorrectionPlan.CodeLines["FLAT_LIGHTING"], PaidStarterCorrectionPlan.CodeLines["WEAK_CONTRAST"],
            PaidStarterCorrectionPlan.GateLines["GEOGRAPHIC_AUTHENTICITY"] }, plan.CorrectionLines);
        Assert.Equal((PaidStarterCorrectionPlan.Held, false, 0, ":retry-1", Run, Art, review),
            (plan.Status, plan.PaidGenerationAuthorized, plan.ProviderCalls, plan.RetryKeySuffix, plan.RunId, plan.SourceArtworkSha256, plan.ReviewId));
        // The staff rationale never enters the plan.
        Assert.DoesNotContain("Recorded staff rationale", PaidStarterCorrectionPlan.Canonical(plan));
        var same = PaidStarterCorrectionPlan.For(E(J("REVISE", ["FLAT_LIGHTING", "WEAK_CONTRAST"], geo: "FAIL")), review)!;
        Assert.Equal(PaidStarterCorrectionPlan.Sha256(plan), PaidStarterCorrectionPlan.Sha256(same));
        Assert.Matches("^[0-9a-f]{64}$", PaidStarterCorrectionPlan.Sha256(plan));
        var other = PaidStarterCorrectionPlan.For(E(J("FAIL", ["FLAT_LIGHTING", "WEAK_CONTRAST"], geo: "FAIL")), review)!;
        Assert.NotEqual(PaidStarterCorrectionPlan.Sha256(plan), PaidStarterCorrectionPlan.Sha256(other));
        // ORIGINALITY gate and REFERENCE_TOO_SIMILAR share one line: listed once.
        var dup = PaidStarterCorrectionPlan.For(E(new("FAIL", "PASS", "PASS", "FAIL", "PASS", false, "r", ["REFERENCE_TOO_SIMILAR"])), review)!;
        Assert.Single(dup.CorrectionLines);
    }

    [Fact]
    public void A_legacy_rejection_without_recorded_reasons_is_not_eligible_and_nothing_is_invented()
    {
        var plan = PaidStarterCorrectionPlan.For(E(J("FAIL", null, parity: "FAIL")), PaidStarterArtworkReview.Id(Run))!;
        Assert.Equal(PaidStarterCorrectionPlan.NoReasons, plan.Status);
        Assert.Empty(plan.RejectionCodes);
        Assert.Equal(new[] { "QUALITY_PARITY" }, plan.FailedGates);
        Assert.False(plan.PaidGenerationAuthorized);
        // An invalid review (unknown code) yields no plan.
        Assert.Null(PaidStarterCorrectionPlan.For(E(J("REVISE", ["NOT_A_CODE"])), PaidStarterArtworkReview.Id(Run)));
    }

    private static WeddingPlannerAuditEvent Qa(PaidStarterArtworkReview.Evidence e, string actor = "reviewer", string? outcome = null, string? detail = null) => new()
    {
        Id = PaidStarterArtworkReview.Id(e.RunId), Action = PaidStarterArtworkReview.Action, ActorType = "OPERATOR", ActorLabel = actor,
        Outcome = outcome ?? e.Review.Decision, Detail = detail ?? JsonSerializer.Serialize(e)
    };

    [Fact]
    public void Independence_and_learning_tally_count_recorded_evidence_only()
    {
        var run = new ControlledAiRun { Id = Run, ActorLabel = "requester" };
        Assert.Equal("INDEPENDENT_OF_REQUESTER", PaidStarterCorrectionPlan.Independence(Qa(E(J("PASS", null))), run));
        Assert.Equal("SAME_PRINCIPAL_AS_REQUESTER", PaidStarterCorrectionPlan.Independence(Qa(E(J("PASS", null)), actor: "requester"), run));

        var r2 = Guid.NewGuid(); var r3 = Guid.NewGuid(); var r4 = Guid.NewGuid(); var r5 = Guid.NewGuid();
        var tally = PaidStarterCorrectionPlan.Count(new (WeddingPlannerAuditEvent, string?)[]
        {
            (Qa(E(J("PASS", null))), "requester"),
            (Qa(E(J("REVISE", ["FLAT_LIGHTING", "WEAK_CONTRAST"], geo: "FAIL"), r2), actor: "same"), "same"),
            (Qa(E(J("FAIL", ["FLAT_LIGHTING"]), r3)), "requester"),
            (Qa(E(J("FAIL", null, parity: "FAIL"), r4)), null),                       // legacy, no reasons
            (Qa(E(J("REVISE", ["FLAT_LIGHTING"]), r5), outcome: "PASS"), null),        // outcome disagrees: unreadable
            (new WeddingPlannerAuditEvent { Id = Guid.NewGuid(), Action = PaidStarterArtworkReview.Action, Outcome = "FAIL", Detail = "{" }, null)
        });
        Assert.Equal((6, 1, 1, 2, 2, 1, 1), (tally.Reviews, tally.Pass, tally.Revise, tally.Fail, tally.Unreadable, tally.SamePrincipal, tally.WithoutRecordedReasons));
        Assert.Equal(2, tally.ByCode["FLAT_LIGHTING"]);
        Assert.Equal(1, tally.ByCode["WEAK_CONTRAST"]);
        Assert.Equal(0, tally.ByCode["QR_FAILURE"]);
        Assert.Equal(16, tally.ByCode.Count);
        Assert.Equal((1, 1), (tally.ByFailedGate["GEOGRAPHIC_AUTHENTICITY"], tally.ByFailedGate["QUALITY_PARITY"]));
        Assert.DoesNotContain("Recorded staff rationale", JsonSerializer.Serialize(tally));
    }

    [Fact]
    public void Quality_tally_route_is_exact_staff_get_only()
    {
        const string path = "/api/internal/creative-preparation/quality-rejections";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativePreparationEnabled: true));
    }
}
