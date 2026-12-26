using Bliss.Api.Operations;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bliss.Api.Controllers;

// Mission Control Factory view (#983): read-only Factory console readings for issuer-bound staff. The production gate admits
// these GETs only with Runtime:StaffConsole:ReadAccessEnabled (prefix internal/factory-console); this controller checks
// IsStaff again and uses the existing server-side Bliss read channel. The token never leaves the server; nothing is stored.
[ApiController]
[Authorize]
[Route("api/internal/factory-console")]
public sealed class StaffFactoryConsoleController(BlissAuthenticationOptions auth, IConfiguration configuration, FactoryConsoleReader reader) : ControllerBase
{
    private string? Token => configuration["FACTORY_CHANNEL_TOKEN_BLISS"];

    [HttpGet("{reading}")]
    public Task<IActionResult> Reading(string reading, CancellationToken ct) => Read(reading, FactoryConsoleReader.RouteFor(reading), ct);

    [HttpGet("mission-receipts/{id}")]
    public Task<IActionResult> MissionReceipt(string id, CancellationToken ct) => Read("mission-receipt", FactoryConsoleReader.ReceiptRoute(id), ct);

    private async Task<IActionResult> Read(string reading, string? route, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!StaffCreativeReadinessController.IsStaff(User, auth)) return StatusCode(403);
        if (route is null) return NotFound(new { error = "FACTORY_READING_NOT_ALLOWED" });
        if (string.IsNullOrWhiteSpace(Token)) return StatusCode(503, new { error = "FACTORY_CHANNEL_NOT_CONFIGURED" });
        var result = await reader.ReadAsync(route, Token, ct);
        if (result.Status != 200) return StatusCode(result.Status, new { error = result.Error });
        return Ok(new
        {
            reading,
            factorySource = FactoryOrigin.UsesStagingDefault ? "STAGING_DEFAULT" : "CONFIGURED",
            readOnly = true,
            delivery = "NOT_SENT",
            payload = result.Payload
        });
    }
}
