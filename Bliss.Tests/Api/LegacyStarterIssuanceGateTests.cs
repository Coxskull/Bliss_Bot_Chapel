using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Security;

namespace Bliss.Tests.Api;

// Issue #891: the fixed-price Starter package is retired as a current offer. Only NEW issuance is refused;
// replays, recovery of an already issued instruction, receipts and reconciliation must keep working.
public sealed class LegacyStarterIssuanceGateTests
{
    private static string Source(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "Bliss.Api", "Controllers", file));

    private const string Gate = "if(auth.LegacyStarterIssuanceRetired)return StatusCode(StatusCodes.Status410Gone,LegacyStarterIssuance.Refusal);";

    [Fact]
    public void Retired_by_default_with_an_explicit_rollback_switch()
    {
        Assert.True(new BlissAuthenticationOptions().LegacyStarterIssuanceRetired);
        var body = JsonSerializer.SerializeToElement(LegacyStarterIssuance.Refusal);
        Assert.Equal("LEGACY_FIXED_PRICE_RETIRED", body.GetProperty("error").GetString());
        Assert.False(body.GetProperty("paymentInitiated").GetBoolean());
        Assert.DoesNotContain("149", body.GetProperty("detail").GetString());
    }

    [Fact]
    public void Staff_new_offer_is_refused_after_the_existing_offer_replay_and_before_any_write()
    {
        var s = Source("StaffCreativePreparationController.cs");
        var action = s.IndexOf("public async Task<IActionResult> Offer(", StringComparison.Ordinal);
        var replay = s.IndexOf("if(existing is not null){", action, StringComparison.Ordinal);
        var newBranch = s.IndexOf("if(existing is null){", action, StringComparison.Ordinal);
        var gate = s.IndexOf(Gate, newBranch, StringComparison.Ordinal);
        var write = s.IndexOf("db.WeddingPlannerAuditEvents.Add(", newBranch, StringComparison.Ordinal);
        Assert.True(action > 0 && replay > action && newBranch > replay, "existing-offer replay precedes the new branch");
        Assert.True(gate > newBranch && gate < write, "gate is inside the new-offer branch, before the write");
    }

    [Fact]
    public void Staff_new_checkout_instruction_is_refused_but_recovery_of_an_issued_one_is_not()
    {
        var s = Source("StaffCreativePreparationController.cs");
        var action = s.IndexOf("public async Task<IActionResult> StarterCheckout(", StringComparison.Ordinal);
        var recovery = s.IndexOf("status=\"INSTRUCTIONS_RECOVERED\"", action, StringComparison.Ordinal);
        var gate = s.IndexOf(Gate, action, StringComparison.Ordinal);
        var write = s.IndexOf("Action=StarterCheckoutIssued", action, StringComparison.Ordinal);
        Assert.True(action > 0 && recovery > action, "recovery path exists");
        Assert.True(gate > recovery && gate < write, "gate follows the recovery return and precedes the new issuance write");
    }

    [Fact]
    public void Customer_new_acceptance_is_refused_but_an_identical_prior_acceptance_replays()
    {
        var s = Source("AdvertiserCampaignDraftsController.cs");
        var accept = s.IndexOf("if(request.Action==\"ACCEPT\"){", StringComparison.Ordinal);
        var priorCheck = s.IndexOf("if(prior is not null &&", accept, StringComparison.Ordinal);
        var newBranch = s.IndexOf("if(prior is null){", accept, StringComparison.Ordinal);
        var gate = s.IndexOf(Gate, newBranch, StringComparison.Ordinal);
        var write = s.IndexOf("Action=StarterServiceOffer.AcceptAction", newBranch, StringComparison.Ordinal);
        Assert.True(accept > 0 && priorCheck > accept && newBranch > priorCheck);
        Assert.True(gate > newBranch && gate < write, "gate is inside the new-acceptance branch, before the write");
        // STATUS and the payment/receipt/package actions are not gated.
        Assert.Equal(1, CountOf(s, Gate));
    }

    [Fact]
    public void Gates_exist_exactly_where_issuance_happens_and_nowhere_else()
    {
        Assert.Equal(2, CountOf(Source("StaffCreativePreparationController.cs"), Gate));
        Assert.Equal(1, CountOf(Source("AdvertiserCampaignDraftsController.cs"), Gate));
    }

    private static int CountOf(string s, string needle)
    {
        var n = 0; var i = 0;
        while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
