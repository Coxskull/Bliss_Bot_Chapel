using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bliss.Api.Controllers;

// AGM-019-T12: Bliss operations inspection for the Factory Inspection Captain (Devin #514), over the
// pinned GitHub workload token only (own audience, switch, workflow pin). Aggregate findings with
// no identifiers; the same projection staff read in-process. Read-only; authorizes nothing.
[ApiController]
[AllowAnonymous]
public sealed class OperationsInspectionReadbackController(BlissDbContext db, IHostEnvironment host) : ControllerBase
{
    [HttpGet(GeminiEngineeringWorkload.OperationsInspectionRoute)]
    public async Task<IActionResult> Readback(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!GeminiEngineeringWorkload.IsOperationsInspectionVerified(HttpContext)) return Unauthorized();
        return Ok(await BlissOperationsInspection.ReadAsync(db, host, ct));
    }
}
