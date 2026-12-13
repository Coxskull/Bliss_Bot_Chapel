using System.Data;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

// AGM-015 T02: read-only, NON-AUTHORIZING preview of the proposed advertiser opportunity verification workflow (see
// OpportunityAuthorityVerification). GET only; there is no write endpoint, and no request field can change authority.
// Closed by default twice over: it needs its own switch (PreviewFlagKey, default off) on top of the commercial review lane
// (switch, allowlisted subject, staff role), and its path is deliberately NOT on the public edge gate, so in production
// request mode it stays unreachable until the owner decides to expose it.
[ApiController]
[Authorize]
[Route("api/internal/opportunity-authority-verification")]
public sealed class StaffOpportunityAuthorityVerificationController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    public const string PreviewFlagKey = "Runtime:OpportunityAuthorityVerification:PreviewEnabled";

    [HttpGet("preview")]
    public async Task<IActionResult> Preview([FromQuery] Guid advertiserId, [FromQuery] Guid opportunityId,
        [FromQuery] string? provenanceKind, [FromQuery] string? provenanceSha256, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!config.GetValue<bool>(PreviewFlagKey) || !CommercialReviewAccess.CanRead(User, auth, config)) return StatusCode(403);
        if (advertiserId == Guid.Empty || opportunityId == Guid.Empty) return BadRequest(new { error = "OPPORTUNITY_SCOPE_REQUIRED" });
        var subject = User.FindFirst("sub")?.Value ?? "";
        OpportunityAuthorityVerification.Preview? preview;
        if (db.Database.IsRelational())
        {
            // One repeatable-read snapshot for every check; always rolled back (nothing is written).
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            preview = await OpportunityAuthorityVerification.EvaluateAsync(db, advertiserId, opportunityId, subject, provenanceKind, provenanceSha256, ct);
            await tx.RollbackAsync(ct);
        }
        else
            preview = await OpportunityAuthorityVerification.EvaluateAsync(db, advertiserId, opportunityId, subject, provenanceKind, provenanceSha256, ct);
        return preview is null ? NotFound(new { error = "OPPORTUNITY_NOT_FOUND" }) : Ok(preview);
    }
}
