using Bliss.Api.Operations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bliss.Api.Controllers;

// AGM-019 Task 8: public read-only catalog for Ask Alpha. No cookies or credentials are used or needed, so any origin
// may read it (the public Ask Alpha page is served from the Vercel portal). Unavailable is explicit (503), never empty.
[ApiController]
[Route("api/public/advertising-real-estate")]
public sealed class PublicAdvertisingRealEstateController(BlueprintPhaseService phases, ILogger<PublicAdvertisingRealEstateController> logger) : ControllerBase
{
    [HttpGet("catalog")]
    [AllowAnonymous]
    public async Task<IActionResult> Catalog(CancellationToken ct)
    {
        Response.Headers.CacheControl = "public, max-age=60";
        Response.Headers.AccessControlAllowOrigin = "*";
        var now = DateTime.UtcNow;
        try
        {
            var (board, geometry) = await phases.PublicCatalogAsync(ct);
            return Ok(PublicRealEstateCatalog.Project(board, geometry, now));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Public Advertising Real Estate catalog unavailable.");
            Response.Headers.CacheControl = "no-store";
            return StatusCode(503, PublicRealEstateCatalog.Unavailable(now));
        }
    }
}
