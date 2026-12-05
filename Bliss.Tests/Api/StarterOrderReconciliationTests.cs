using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;
public sealed class StarterOrderReconciliationTests
{
    [Fact]
    public void Reference_must_identify_exact_immutable_quote_version()
    {
        var id = Guid.NewGuid();
        Assert.True(AdvertiserOperatorReviewController.ExactQuoteReference(id.ToString("D"),id));
        Assert.True(AdvertiserOperatorReviewController.ExactQuoteReference(id.ToString("N"),id));
        Assert.False(AdvertiserOperatorReviewController.ExactQuoteReference(null,id));
        Assert.False(AdvertiserOperatorReviewController.ExactQuoteReference(Guid.NewGuid().ToString("D"),id));
        Assert.False(AdvertiserOperatorReviewController.ExactQuoteReference("starter",id));
    }
    [Fact]
    public void New_reconciliation_requires_fresh_independent_payment_evidence()
    {
        var now = DateTimeOffset.UtcNow;
        bool Fresh(Bliss.Api.Operations.StarterLivePaymentReadback.Evidence? evidence) =>
            AdvertiserOperatorReviewController.FreshPaymentEvidence(evidence, now);
        Assert.False(Fresh(null));
        Assert.False(Fresh(new(false, "REFUSED", now)));
        Assert.False(Fresh(new(true, "VERIFIED", null)));
        Assert.False(Fresh(new(true, "VERIFIED", now.AddSeconds(-31))));
        Assert.False(Fresh(new(true, "VERIFIED", now.AddSeconds(1))));
        Assert.True(Fresh(new(true, "VERIFIED", now.AddSeconds(-30))));
        Assert.True(Fresh(new(true, "VERIFIED", now)));
    }

    [Fact]
    public void Receipt_offer_binding_accepts_only_nonempty_exact_guid_references()
    {
        var id = Guid.NewGuid();
        Assert.Equal<Guid?>(id, AdvertiserOperatorReviewController.ReceiptOfferReference(id.ToString("D")));
        Assert.Equal<Guid?>(id, AdvertiserOperatorReviewController.ReceiptOfferReference(id.ToString("N")));
        Assert.Null(AdvertiserOperatorReviewController.ReceiptOfferReference(null));
        Assert.Null(AdvertiserOperatorReviewController.ReceiptOfferReference("starter"));
        Assert.Null(AdvertiserOperatorReviewController.ReceiptOfferReference(id.ToString("B")));
        Assert.Null(AdvertiserOperatorReviewController.ReceiptOfferReference(Guid.Empty.ToString("D")));
    }

    [Fact]
    public void Readback_requires_exact_durable_audit_and_keeps_unknown_evidence_held()
    {
        var version = Guid.NewGuid();
        var campaign = Guid.NewGuid();
        const string eventId = "evt_fixture";
        var digest = AdvertiserOperatorReviewController.StarterReceiptDigest("cs_live_fixture", "pi_fixture");
        var audit = new Bliss.Domain.Entities.WeddingPlannerAuditEvent
        {
            Id = AdvertiserOperatorReviewController.StarterReceiptKey(digest),
            Action = AdvertiserOperatorReviewController.StarterReconciliationAction,
            Outcome = "RECONCILED", RequestId = eventId,
            Detail = $"quote:{version:N}:{campaign:N}:{digest}"
        };
        string Status(string? reference, string evt, Bliss.Domain.Entities.WeddingPlannerAuditEvent? entry) =>
            AdvertiserOperatorReviewController.StarterReceiptStatus(reference, evt, digest, entry);
        Assert.Equal("SIGNED_NOTIFICATION_PENDING_ORDER_RECONCILIATION", Status(version.ToString("D"), eventId, null));
        Assert.Equal("RECONCILED_BY_OPERATOR", Status(version.ToString("D"), eventId, audit));
        Assert.Equal("RECONCILED_BY_OPERATOR", Status(version.ToString("N"), eventId, audit));
        Assert.Equal("RECONCILIATION_REVIEW_REQUIRED", Status(Guid.NewGuid().ToString(), eventId, audit));
        Assert.Equal("RECONCILIATION_REVIEW_REQUIRED", Status(version.ToString(), "evt_other", audit));
        audit.Detail = $"quote:{version:N}:{campaign:N}:wrong";
        Assert.Equal("RECONCILIATION_REVIEW_REQUIRED", Status(version.ToString(), eventId, audit));
    }

    [Fact]
    public void Reconciliation_is_exact_post_only()
    {
        const string path = "/api/advertisers/operator-review/starter-reconcile";
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path+"/other")));
    }

    [Fact]
    public void Signed_stripe_notification_passes_the_registration_gate_only_when_the_receiver_is_enabled()
    {
        const string path = "/webhooks/stripe/starter";
        Assert.Equal(path, PublicAdvertiserRegistrationGate.StarterStripeWebhookPath);
        // Disabled receiver: unchanged closed surface, including every other flag combination.
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), true, true, true));
        // Enabled: exact POST only; no GET/HEAD, prefix, suffix, case variant or sibling route.
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), starterStripeWebhookEnabled: true));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("post", new PathString(path), starterStripeWebhookEnabled: true));
        foreach (var method in new[] { "GET", "HEAD", "PUT", "DELETE", "PATCH", "OPTIONS" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path), starterStripeWebhookEnabled: true));
        foreach (var other in new[] { "/webhooks/stripe", "/webhooks/stripe/starter/", "/webhooks/stripe/starter/x",
                     "/Webhooks/Stripe/Starter", "/webhooks/stripe/other", "/api/webhooks/stripe/starter" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(other), starterStripeWebhookEnabled: true));
        // Enabling the receiver opens nothing else.
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/starter-video/render-dispatch"), starterStripeWebhookEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/creative-preparation/queue"), starterStripeWebhookEnabled: true));
    }

    [Fact]
    public async Task Registration_gate_forwards_the_enabled_signed_notification_and_refuses_it_otherwise()
    {
        async Task<(int Status, bool Forwarded)> Send(string method, bool enabled)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = "/webhooks/stripe/starter";
            context.Response.Body = new MemoryStream();
            var forwarded = false;
            await PublicAdvertiserRegistrationGate.InvokeAsync(context, () => { forwarded = true; return Task.CompletedTask; },
                starterStripeWebhookEnabled: enabled);
            return (context.Response.StatusCode, forwarded);
        }
        Assert.Equal((200, true), await Send("POST", true));
        Assert.Equal((503, false), await Send("POST", false));
        Assert.Equal((503, false), await Send("GET", true));
    }
}
