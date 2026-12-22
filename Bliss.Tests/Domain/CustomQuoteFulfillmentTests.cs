using Bliss.Domain.Commercial;
using Xunit;
using static Bliss.Domain.Commercial.CustomQuoteFulfillment;

namespace Bliss.Tests.Domain;

public sealed class CustomQuoteFulfillmentTests
{
    private static Attempt A(int n, bool bound, params AttemptEvent[] events) => new(n, bound, events.ToHashSet());

    private static Stage D(string state, bool payments, Attempt[] attempts, params string[] observations) =>
        Derive(new Evidence(state, payments, attempts, observations));

    [Fact]
    public void Production_is_authorized_only_by_exactly_one_verified_settlement_of_the_accepted_offer()
    {
        var paid = D("ACCEPTED", true, [A(1, true, AttemptEvent.SessionExpiredUnpaid), A(2, true, AttemptEvent.PaymentLinked)], "MATCHED");
        Assert.Equal("PAID_READY_FOR_PRODUCTION", paid.Code);
        Assert.True(paid.ProductionAuthorized);
        Assert.True(ForStaff(paid, new("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], ["MATCHED"]), true).StartProduction);

        // Linked but not yet settled, or settled while another payment is held or contradicted: no production.
        Assert.Equal("PAYMENT_VERIFICATION", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)]).Code);
        Assert.Equal("PAYMENT_REVIEW", D("ACCEPTED", true,
            [A(1, true, AttemptEvent.SessionExpiredUnpaid, AttemptEvent.HeldForReconciliation), A(2, true, AttemptEvent.PaymentLinked)], "MATCHED").Code);
        Assert.Equal("PAYMENT_REVIEW", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "MATCHED", "DUPLICATE").Code);   // second payment
        Assert.Equal("PAID_READY_FOR_PRODUCTION",
            D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "MATCHED", DuplicateSamePayment).Code);                  // re-observed
        foreach (var code in Codes.Where(c => c != "PAID_READY_FOR_PRODUCTION"))
            Assert.False(new Stage(code, "", None).ProductionAuthorized);
    }

    [Fact]
    public void Contradictory_evidence_is_review_required_never_advanced()
    {
        Assert.Equal("REVIEW_REQUIRED", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "MATCHED", "MATCHED").Code);
        Assert.Equal("REVIEW_REQUIRED", D("ACCEPTED", true, [A(1, true)], "MATCHED").Code);                       // settled, nothing linked
        Assert.Equal("REVIEW_REQUIRED", D("ACCEPTED", true,
            [A(1, true, AttemptEvent.PaymentLinked), A(2, true, AttemptEvent.PaymentLinked)]).Code);              // two linked payments
        Assert.Equal("REVIEW_REQUIRED", D("AWAITING_ACCEPTANCE", true, [A(1, true)]).Code);                      // payment before acceptance
        Assert.Equal("REVIEW_REQUIRED", D("SUPERSEDED", false, [], "MATCHED").Code);
        Assert.Equal("REVIEW_REQUIRED", D("ACCEPTED", true, [A(2, true)]).Code);                                 // attempts not 1..n
        Assert.Equal("REVIEW_REQUIRED", D("UNKNOWN_STATE", true, []).Code);
        Assert.False(D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "MATCHED", "MATCHED").ProductionAuthorized);
    }

    [Fact]
    public void Pre_payment_stages_follow_the_recorded_attempt_lifecycle()
    {
        Assert.Equal("AWAITING_ACCEPTANCE", D("AWAITING_ACCEPTANCE", true, []).Code);
        Assert.Equal("SUPERSEDED", D("SUPERSEDED", true, []).Code);
        Assert.Equal("EXPIRED", D("EXPIRED", true, []).Code);
        Assert.Equal("AWAITING_PAYMENT_INSTRUCTIONS", D("ACCEPTED", false, []).Code);                            // stage 5 not installed
        Assert.Equal("AWAITING_CHECKOUT", D("ACCEPTED", true, []).Code);
        Assert.Equal("AWAITING_PAYMENT", D("ACCEPTED", true, [A(1, true)]).Code);                                 // open session
        Assert.Equal("AWAITING_PAYMENT", D("ACCEPTED", true, [A(1, false)]).Code);                                // creation outcome unknown
        Assert.Equal("AWAITING_CHECKOUT", D("ACCEPTED", true, [A(1, false, AttemptEvent.CreationFailedConfirmed)]).Code);
        Assert.Equal("AWAITING_CHECKOUT", D("ACCEPTED", true, [A(1, true, AttemptEvent.SessionExpiredUnpaid)], "NOT_PAID").Code);
        Assert.Equal("PAYMENT_PENDING", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentPending)]).Code);
        Assert.Equal("PAYMENT_REVIEW", D("ACCEPTED", true, [A(1, true, AttemptEvent.HeldForReconciliation)]).Code);
        Assert.Equal("PAYMENT_REVIEW", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "AMOUNT_MISMATCH").Code);
        Assert.Equal("PAYMENT_REVIEW", D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentLinked)], "TEST_MODE").Code);
        Assert.All(new[] { D("ACCEPTED", true, []), D("ACCEPTED", true, [A(1, true)]), D("ACCEPTED", true, [A(1, true, AttemptEvent.PaymentPending)]) },
            s => Assert.Contains(s.Code, Codes));
    }

    [Fact]
    public void Capabilities_never_offer_an_action_the_stage_does_not_allow()
    {
        var checkout = D("ACCEPTED", true, []);
        Assert.Equal(new AdvertiserCapabilities(false, true, false), ForAdvertiser(checkout, true, true));
        Assert.Equal(new AdvertiserCapabilities(false, false, false), ForAdvertiser(checkout, true, false));     // checkout disabled
        Assert.Equal(new AdvertiserCapabilities(false, false, true), ForAdvertiser(D("ACCEPTED", true, [A(1, true)]), true, true));
        Assert.Equal(new AdvertiserCapabilities(true, false, false), ForAdvertiser(D("AWAITING_ACCEPTANCE", true, []), true, true));
        foreach (var stage in new[] { "PAYMENT_PENDING", "PAYMENT_VERIFICATION", "PAYMENT_REVIEW", "PAID_READY_FOR_PRODUCTION", "REVIEW_REQUIRED", "EXPIRED", "SUPERSEDED" })
            Assert.Equal(new AdvertiserCapabilities(false, false, false), ForAdvertiser(new Stage(stage, "", None), true, true));

        var open = new Evidence("ACCEPTED", true, [A(1, true)], []);
        Assert.True(ForStaff(Derive(open), open, true).Reconcile);
        Assert.False(ForStaff(Derive(open), open, false).Reconcile);                                               // not configured
        var unbound = new Evidence("ACCEPTED", true, [A(1, false)], []);
        Assert.False(ForStaff(Derive(unbound), unbound, true).Reconcile);                                          // nothing to read
        Assert.False(ForStaff(Derive(open), open, true).StartProduction);
        var review = new Evidence("ACCEPTED", true, [A(1, true, AttemptEvent.HeldForReconciliation)], []);
        Assert.Equal(new StaffCapabilities(true, false, true), ForStaff(Derive(review), review, true));
    }
}
