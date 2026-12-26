using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Controllers;

public sealed record SyntheticOpportunityFixtureRequest(Guid RequestKey, Guid AdvertiserId, string? Name, string? Category,
    string? MarketCountryCode, string? Language);

// Chapel TEST acceptance (#575 8088156027): matching needs an ACTIVE opportunity, and every real opportunity in production is
// an advertiser's DRAFT. This creates a NEW, clearly labelled SYNTHETIC_FIXTURE program and ACTIVE opportunity for an existing
// advertiser. It never reads or changes an existing opportunity; SYNTHETIC_FIXTURE records can never be verified
// (OpportunityAuthorityVerification), so they cannot become real quotes, placements, sends or payments, and the binding queue
// labels them SYNTHETIC_ONLY. Idempotent on RequestKey (the opportunity id).
[ApiController]
[Route("api/advertiser-opportunities/synthetic-fixtures")]
public sealed class SyntheticOpportunityFixturesController(BlissDbContext db) : ControllerBase
{
    public const string ProgramMarker = "alpha-synthetic-fixture";
    public const string ExternalPrefix = "alpha-test-";
    public const string FixtureDescription =
        "Synthetic TEST fixture for Chapel acceptance. Never verified, quoted, placed, sent or paid.";

    [Authorize(Policy = BlissAuthorization.WritePolicy)]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SyntheticOpportunityFixtureRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var name = request.Name?.Trim();
        var category = string.IsNullOrWhiteSpace(request.Category) ? null : request.Category.Trim();
        var country = string.IsNullOrWhiteSpace(request.MarketCountryCode) ? null : request.MarketCountryCode.Trim();
        var language = string.IsNullOrWhiteSpace(request.Language) ? null : request.Language.Trim();
        if (request.RequestKey == Guid.Empty || request.AdvertiserId == Guid.Empty
            || name is null || !name.StartsWith("TEST ", StringComparison.Ordinal) || name.Length is < 6 or > 200 || name.Any(char.IsControl)
            || category is { Length: > 128 } || (category?.Any(char.IsControl) ?? false)
            || (country is not null && (country.Length != 2 || !country.All(c => c is >= 'A' and <= 'Z')))
            || (language is not null && (language.Length > 64 || language.Any(char.IsControl))))
            return BadRequest(new { error = "SYNTHETIC_FIXTURE_REQUEST_INVALID",
                detail = "A request key, an existing advertiser and a name starting with \"TEST \" are required." });

        var existing = await db.AdvertiserOpportunities.AsNoTracking().Include(x => x.AdvertiserProgram)
            .SingleOrDefaultAsync(x => x.Id == request.RequestKey, ct);
        if (existing is not null)
            return existing.AuthorityStatus == RecordAuthorityStatuses.SyntheticFixture && existing.Name == name
                && existing.AdvertiserProgram.AdvertiserId == request.AdvertiserId
                    ? Ok(View(existing, existing.AdvertiserProgramId, true))
                    : Conflict(new { error = "SYNTHETIC_FIXTURE_REQUEST_CONFLICT" });
        if (!await db.Advertisers.AnyAsync(x => x.Id == request.AdvertiserId, ct))
            return NotFound(new { error = "ADVERTISER_NOT_FOUND" });

        var program = new AdvertiserProgram { Id = Guid.NewGuid(), AdvertiserId = request.AdvertiserId, Name = name,
            ExternalProgramId = ProgramMarker, Status = EntityStatuses.Active };
        var opportunity = new AdvertiserOpportunity { Id = request.RequestKey, AdvertiserProgramId = program.Id, Name = name,
            Category = category, MarketCountryCode = country, Language = language, Description = FixtureDescription,
            ExternalOpportunityId = ExternalPrefix + request.RequestKey.ToString("N"),
            Status = EntityStatuses.Active, AuthorityStatus = RecordAuthorityStatuses.SyntheticFixture };
        db.AdvertiserPrograms.Add(program);
        db.AdvertiserOpportunities.Add(opportunity);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // A concurrent request with the same key: answer from what was stored.
            db.ChangeTracker.Clear();
            var stored = await db.AdvertiserOpportunities.AsNoTracking().Include(x => x.AdvertiserProgram)
                .SingleOrDefaultAsync(x => x.Id == request.RequestKey, ct);
            return stored is not null && stored.AuthorityStatus == RecordAuthorityStatuses.SyntheticFixture && stored.Name == name
                ? Ok(View(stored, stored.AdvertiserProgramId, true)) : Conflict(new { error = "SYNTHETIC_FIXTURE_REQUEST_CONFLICT" });
        }
        return StatusCode(201, View(opportunity, program.Id, false));
    }

    private static object View(AdvertiserOpportunity o, Guid programId, bool replay) => new
    {
        opportunityId = o.Id, advertiserProgramId = programId, name = o.Name, status = o.Status, authorityStatus = o.AuthorityStatus,
        externalOpportunityId = o.ExternalOpportunityId, isReplay = replay,
        syntheticOnly = true, verifiable = false, delivery = "NOT_SENT", payment = "NONE"
    };
}
