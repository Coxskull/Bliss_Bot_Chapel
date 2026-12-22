using Bliss.Domain.Commercial;
using Xunit;
using static Bliss.Domain.Commercial.CustomQuoteProductionLifecycle;

namespace Bliss.Tests.Domain;

public sealed class CustomQuoteProductionTests
{
    private static readonly string Art = new('a', 64), Other = new('b', 64);   // letters, so an uppercase variant really differs

    private static List<Recorded> H(params (string Event, string? Artifact)[] events) => events.Select(e => new Recorded(e.Event, e.Artifact)).ToList();

    [Fact]
    public void The_lifecycle_advances_only_in_order_with_qa_and_delivery_bound_to_one_artifact()
    {
        var h = H();
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, InProduction, null, false));       // the NULL-stage trap: nothing skips the brief
        Assert.Null(Refusal(h, BriefRecorded, null, false));
        h = H((BriefRecorded, null));
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, QaPassed, Art, false));
        Assert.Null(Refusal(h, InProduction, null, false));
        h = H((BriefRecorded, null), (InProduction, null));
        Assert.Equal("PRODUCTION_ARTIFACT_REQUIRED_EXACTLY_FOR_QA_AND_DELIVERY", Refusal(h, QaPassed, null, false));
        Assert.Equal("PRODUCTION_ARTIFACT_REQUIRED_EXACTLY_FOR_QA_AND_DELIVERY", Refusal(h, QaPassed, Art.ToUpperInvariant(), false));
        Assert.Null(Refusal(h, QaPassed, Art, false));
        h = H((BriefRecorded, null), (InProduction, null), (QaPassed, Art));
        Assert.Equal("PRODUCTION_DELIVERY_NOT_QA_ARTIFACT", Refusal(h, Delivered, Other, false));
        Assert.Null(Refusal(h, Delivered, Art, false));
        h = H((BriefRecorded, null), (InProduction, null), (QaPassed, Art), (Delivered, Art));
        Assert.Equal("PRODUCTION_ARTIFACT_REQUIRED_EXACTLY_FOR_QA_AND_DELIVERY", Refusal(h, CustomerAccepted, Art, false));
        Assert.Null(Refusal(h, CustomerAccepted, null, false));
        h.Add(new(CustomerAccepted, null));
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, OnHold, null, false));              // nothing after completion
        Assert.Equal("PRODUCTION_EVENT_UNKNOWN", Refusal(h, "SHIPPED", null, false));
    }

    [Fact]
    public void A_hold_blocks_progress_until_resumed_and_a_payment_hold_blocks_every_forward_step()
    {
        var h = H((BriefRecorded, null), (OnHold, null));
        Assert.Equal((BriefRecorded, true), State(h));
        Assert.Equal("PRODUCTION_ON_HOLD", Refusal(h, InProduction, null, false));
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, OnHold, null, false));
        Assert.Null(Refusal(h, Resumed, null, false));
        Assert.Equal("PRODUCTION_PAYMENT_HELD", Refusal(h, Resumed, null, true));
        h.Add(new(Resumed, null));
        Assert.Equal((BriefRecorded, false), State(h));
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, Resumed, null, false));
        Assert.Equal("PRODUCTION_PAYMENT_HELD", Refusal(h, InProduction, null, true));
        Assert.Null(Refusal(h, OnHold, null, true));                                                 // pausing is always allowed
    }

    [Fact]
    public void The_customer_facing_stage_follows_production()
    {
        Assert.Equal("IN_PRODUCTION", FulfillmentStage(H()));
        Assert.Equal("IN_PRODUCTION", FulfillmentStage(H((BriefRecorded, null), (InProduction, null), (QaPassed, Art))));
        Assert.Equal("PRODUCTION_ON_HOLD", FulfillmentStage(H((BriefRecorded, null), (OnHold, null))));
        Assert.Equal("DELIVERED", FulfillmentStage(H((BriefRecorded, null), (InProduction, null), (QaPassed, Art), (Delivered, Art))));
        Assert.Equal("COMPLETED", FulfillmentStage(H((BriefRecorded, null), (InProduction, null), (QaPassed, Art), (Delivered, Art), (CustomerAccepted, null))));
    }

    [Fact]
    public void Fulfillment_moves_into_production_only_from_a_clean_settlement_and_payment_review_still_dominates()
    {
        CustomQuoteFulfillment.Attempt Linked() => new(1, true, new HashSet<AttemptEvent> { AttemptEvent.PaymentLinked });
        var paid = new CustomQuoteFulfillment.Evidence("ACCEPTED", true, [Linked()], ["MATCHED"]);
        Assert.Equal("PAID_READY_FOR_PRODUCTION", CustomQuoteFulfillment.Derive(paid).Code);
        Assert.True(CustomQuoteFulfillment.ForStaff(CustomQuoteFulfillment.Derive(paid), paid, true).StartProduction);

        var opened = paid with { Production = H((BriefRecorded, null)) };
        var stage = CustomQuoteFulfillment.Derive(opened);
        Assert.Equal("IN_PRODUCTION", stage.Code);
        var staff = CustomQuoteFulfillment.ForStaff(stage, opened, true);
        Assert.False(staff.StartProduction);                                                         // never a second order
        Assert.True(staff.RecordProduction);
        Assert.Equal("COMPLETED", CustomQuoteFulfillment.Derive(paid with
        {
            Production = H((BriefRecorded, null), (InProduction, null), (QaPassed, Art), (Delivered, Art), (CustomerAccepted, null))
        }).Code);
        Assert.False(CustomQuoteFulfillment.ForStaff(CustomQuoteFulfillment.Derive(paid with
        {
            Production = H((BriefRecorded, null), (InProduction, null), (QaPassed, Art), (Delivered, Art), (CustomerAccepted, null))
        }), paid, true).RecordProduction);

        // A later refund/dispute hold returns the order to payment review even with production open.
        var reversed = opened with
        {
            Attempts = [new(1, true, new HashSet<AttemptEvent> { AttemptEvent.PaymentLinked, AttemptEvent.HeldForReconciliation })]
        };
        Assert.Equal("PAYMENT_REVIEW", CustomQuoteFulfillment.Derive(reversed).Code);
        Assert.False(CustomQuoteFulfillment.ForStaff(CustomQuoteFulfillment.Derive(reversed), reversed, true).RecordProduction);

        // A production order without a settlement is contradictory evidence.
        Assert.Equal("REVIEW_REQUIRED", CustomQuoteFulfillment.Derive(new("ACCEPTED", true, [Linked()], [], H((BriefRecorded, null)))).Code);
    }

    // 7931978325: opening, every forward step and RESUMED share ONE payment predicate, with the database's precedence:
    // settlement not unique, then an observation needing review, then a held payment. ON_HOLD is never blocked by it, and
    // the order of the lifecycle checks (sequence, order, hold) still comes first.
    [Fact]
    public void Forward_steps_and_resume_share_the_opening_payment_predicate_and_its_precedence()
    {
        Assert.Null(PaymentBlock(1, false, false));
        Assert.Equal("PRODUCTION_SETTLEMENT_NOT_UNIQUE", PaymentBlock(0, false, false));
        Assert.Equal("PRODUCTION_SETTLEMENT_NOT_UNIQUE", PaymentBlock(2, true, true));
        Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", PaymentBlock(1, true, true));
        Assert.Equal("PRODUCTION_PAYMENT_HELD", PaymentBlock(1, false, true));

        var review = PaymentBlock(1, true, false);
        var h = H((BriefRecorded, null));
        Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", Refusal(h, InProduction, null, review));
        Assert.Equal("PRODUCTION_EVENT_OUT_OF_ORDER", Refusal(h, QaPassed, Art, review));   // lifecycle order is checked first
        Assert.Null(Refusal(h, OnHold, null, review));                                      // a production hold is always allowed
        h.Add(new(OnHold, null));
        Assert.Equal("PRODUCTION_PAYMENT_REVIEW_REQUIRED", Refusal(h, Resumed, null, review));
        Assert.Equal("PRODUCTION_ON_HOLD", Refusal(h, InProduction, null, review));
        Assert.Null(Refusal(h, Resumed, null, (string?)null));
        // The legacy boolean form is the held-only case of the same predicate.
        Assert.Equal(Refusal(h, Resumed, null, true), Refusal(h, Resumed, null, PaymentBlock(1, false, true)));
    }
}
