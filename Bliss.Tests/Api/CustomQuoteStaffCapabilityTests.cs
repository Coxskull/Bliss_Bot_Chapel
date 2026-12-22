using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Domain.Commercial;

namespace Bliss.Tests.Api;

// Bridge 7933053492: the staff orders readback advertised startProduction / recordProduction from the fulfillment stage
// alone, even with the production switch off or the stage 7 schema absent, while the write actions require both. The
// advertised controls now require that the action could actually run (switch on AND schema installed); financial
// readiness stays reported separately (fulfillment.productionAuthorized). Reconcile and review are unaffected.
public sealed class CustomQuoteStaffCapabilityTests
{
    private static JsonElement View(CustomQuoteFulfillment.StaffCapabilities can, bool productionExecutable) =>
        JsonSerializer.SerializeToElement(StaffCustomQuoteDeskController.StaffCapabilityView(can, productionExecutable));

    [Theory]
    [InlineData(true, true)]    // switch on, schema installed
    [InlineData(false, false)]  // switch off, or schema absent
    public void Production_controls_are_advertised_only_when_executable(bool executable, bool expected)
    {
        var all = new CustomQuoteFulfillment.StaffCapabilities(Reconcile: true, StartProduction: true, ResolvePaymentReview: true, RecordProduction: true);
        var view = View(all, executable);
        Assert.Equal(expected, view.GetProperty("startProduction").GetBoolean());
        Assert.Equal(expected, view.GetProperty("recordProduction").GetBoolean());
        Assert.True(view.GetProperty("reconcile").GetBoolean());
        Assert.True(view.GetProperty("resolvePaymentReview").GetBoolean());

        // Never advertised when the stage itself does not allow it, executable or not.
        var none = new CustomQuoteFulfillment.StaffCapabilities(false, false, false, false);
        var closed = View(none, executable);
        foreach (var name in new[] { "reconcile", "startProduction", "resolvePaymentReview", "recordProduction" })
            Assert.False(closed.GetProperty(name).GetBoolean(), name);
    }
}
