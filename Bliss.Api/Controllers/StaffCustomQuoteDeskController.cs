using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Bliss.Api.Controllers;

// Issue #891 stage 3: staff Commercial Desk composer (see CustomQuoteDesk). Default-off (Runtime:CustomQuoteDesk:Enabled);
// issuance needs Runtime:CustomQuoteDesk:IssuanceEnabled as well, the server binding key, the stage 2 schema, the exact
// preview the issuer reviewed, and an issuer other than the plan author. Issuing records an offer only: the customer is
// not shown it until stage 4, and no payment instruction exists until stage 5.
[ApiController]
[Authorize]
[Route("api/internal/custom-quote-desk")]
public sealed class StaffCustomQuoteDeskController(BlissDbContext db, BlissAuthenticationOptions auth, IConfiguration config) : ControllerBase
{
    public sealed record PreviewRequest(Guid QuoteId, int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints,
        string? TaxSourceReference, bool TaxVerified, int ValidDays);
    public sealed record IssueRequest(Guid QuoteId, int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints,
        string? TaxSourceReference, bool TaxVerified, int ValidDays, string? PreviewSha256, Guid IdempotencyKey, bool TermsReviewed);

    private bool Allowed() => CustomQuoteDesk.DeskEnabled(config) && auth.StaffCreativePreparationRequested
        && StaffCreativeReadinessController.IsStaff(User, auth);

    public static bool ValidInput(Guid quoteId, string? jurisdiction, string? source) =>
        quoteId != Guid.Empty && jurisdiction is { Length: > 0 and <= 40 } && !jurisdiction.Any(char.IsControl)
        && source is { Length: > 0 and <= 200 } && !source.Any(char.IsControl);

    private string? ConnectionString() => db.Database.GetConnectionString();

    [HttpPost("preview")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Preview([FromBody] PreviewRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (!ValidInput(request.QuoteId, request.TaxJurisdiction, request.TaxSourceReference)) return BadRequest();
        try
        {
            var now = DateTime.UtcNow;
            var snapshot = await CustomQuoteDesk.LoadAsync(db, request.QuoteId, now, ct);
            if (snapshot is null) return NotFound();
            await using var connection = new NpgsqlConnection(ConnectionString());
            await connection.OpenAsync(ct);
            var schema = await CustomQuoteOfferStore.SchemaPresentAsync(connection, ct);
            var version = schema ? await CustomQuoteOfferStore.NextVersionAsync(connection, null, request.QuoteId, ct) : 1;
            var input = new CustomQuoteDesk.DeskInput(request.MarginBasisPoints, request.TaxJurisdiction, request.TaxBasisPoints,
                request.TaxSourceReference, request.TaxVerified, request.ValidDays);
            var composition = CustomQuoteDesk.Compose(snapshot, input, version, new DateTimeOffset(now));
            var blockers = IssuanceBlockers(schema, snapshot);
            if (!CustomQuoteDesk.IssuanceEnabled(config)) blockers.Add("CUSTOM_QUOTE_ISSUANCE_DISABLED");
            if (CustomQuoteDesk.BindingKey(config) is null) blockers.Add("CUSTOM_QUOTE_BINDING_KEY_NOT_CONFIGURED");
            var c = composition.Computation;
            return Ok(new
            {
                quoteId = snapshot.QuoteId, offerVersion = version, status = composition.Missing.Count == 0 ? "READY" : "INFORMATION_REQUIRED",
                informationRequired = composition.Missing, issuanceBlockers = blockers,
                issuable = composition.Missing.Count == 0 && blockers.Count == 0,
                currency = snapshot.VersionCurrency, subtotalMinor = c?.SubtotalMinor, marginMinor = c?.MarginMinor, taxMinor = c?.TaxMinor,
                totalMinor = c?.TotalMinor,
                totalFormatted = c?.TotalMinor is long t && Iso4217.TryExponent(snapshot.VersionCurrency, out _) ? Iso4217.Format(t, snapshot.VersionCurrency) : null,
                previewSha256 = composition.PreviewSha256,
                offered = false, shownToCustomer = false, paymentInitiated = false
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    [HttpPost("issue")]
    [EnableRateLimiting(BlissRateLimitPolicies.Writes)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Issue([FromBody] IssueRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Allowed()) return StatusCode(403);
        if (!CustomQuoteDesk.IssuanceEnabled(config))
            return StatusCode(409, new { error = "CUSTOM_QUOTE_ISSUANCE_DISABLED", offered = false, paymentInitiated = false });
        var subject = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128) return StatusCode(403);
        if (!ValidInput(request.QuoteId, request.TaxJurisdiction, request.TaxSourceReference) || request.IdempotencyKey == Guid.Empty
            || !request.TermsReviewed || request.PreviewSha256 is not { Length: 64 }) return BadRequest();
        var key = CustomQuoteDesk.BindingKey(config);
        if (key is null) return StatusCode(503, new { error = "CUSTOM_QUOTE_BINDING_KEY_NOT_CONFIGURED", offered = false });
        try
        {
            var now = DateTime.UtcNow;
            var snapshot = await CustomQuoteDesk.LoadAsync(db, request.QuoteId, now, ct);
            if (snapshot is null) return NotFound();
            await using (var probe = new NpgsqlConnection(ConnectionString()))
            {
                await probe.OpenAsync(ct);
                var blockers = IssuanceBlockers(await CustomQuoteOfferStore.SchemaPresentAsync(probe, ct), snapshot);
                if (string.Equals(snapshot.VersionAuthor, subject, StringComparison.Ordinal)) blockers.Add("ISSUER_MUST_DIFFER_FROM_PLAN_AUTHOR");
                if (blockers.Count > 0) return Conflict(new { error = "CUSTOM_QUOTE_ISSUANCE_BLOCKED", issuanceBlockers = blockers, offered = false });
            }
            var input = new CustomQuoteDesk.DeskInput(request.MarginBasisPoints, request.TaxJurisdiction, request.TaxBasisPoints,
                request.TaxSourceReference, request.TaxVerified, request.ValidDays);
            var result = await CustomQuoteOfferStore.IssueAsync(ConnectionString()!, request.QuoteId,
                version => CustomQuoteDesk.Compose(snapshot, input, version, new DateTimeOffset(now)),
                key, subject, snapshot.ApprovalDecisionId ?? Guid.Empty, request.IdempotencyKey.ToString("D"), request.PreviewSha256, ct);
            if (result.Offer is not { } o)
                return Conflict(new { error = result.RefusalCode, offered = false, paymentInitiated = false });
            return Ok(new
            {
                offerId = o.Id, quoteId = o.QuoteId, offerVersion = o.VersionNumber, orderReference = o.OrderReference,
                amountMinor = o.AmountMinor, currency = o.CurrencyCode, amountFormatted = Iso4217.Format(o.AmountMinor, o.CurrencyCode),
                issuedAt = o.IssuedAt, expiresAt = o.ExpiresAt, replay = result.Replay,
                shownToCustomer = false, paymentInitiated = false
            });
        }
        catch (System.Data.Common.DbException) { return StatusCode(503); }
    }

    private static List<string> IssuanceBlockers(bool schemaPresent, CustomQuoteDesk.DeskSnapshot snapshot)
    {
        var blockers = new List<string>();
        if (!schemaPresent) blockers.Add("CUSTOM_QUOTE_SCHEMA_ABSENT");
        if (snapshot.ApprovalDecisionId is null) blockers.Add("APPROVAL_DECISION_REQUIRED");
        return blockers;
    }
}
