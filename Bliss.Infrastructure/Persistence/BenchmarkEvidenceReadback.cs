using Bliss.Domain.Economics;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Infrastructure.Persistence;

/// <summary>One promoted benchmark with its Supplier Research evidence (AGM-015 section 05). Never price or quote authority.</summary>
public sealed record BenchmarkEvidenceItem(
    Guid ObservationId, Guid? GeographicMarketId, string? MarketCode, string Metric, decimal? Value, decimal? RangeLow, decimal? RangeHigh,
    string? Currency, int? CurrencyExponent, DateOnly? PublicationDate, DateTime RetrievedAt, string ConfidenceLevel,
    string VerificationStatus, string? SourceName, string? SourceUrl, bool SourceApproved, BenchmarkEvidenceProfile? EvidenceProfile,
    IReadOnlyList<string> EvidenceMissing)
{
    public bool EvidenceComplete => EvidenceMissing.Count == 0;
}

/// <summary>A stable keyset page: at most <c>scanLimit</c> observations scanned in id order; <c>NextAfter</c> is set
/// whenever more remain, so a media filter applied after the scan never silently drops rows.</summary>
public sealed record BenchmarkEvidencePage(IReadOnlyList<BenchmarkEvidenceItem> Items, int Scanned, Guid? NextAfter);

public static class BenchmarkEvidenceReadback
{
    public const int DefaultScanLimit = 500;

    public static async Task<BenchmarkEvidencePage> PageAsync(BlissDbContext db, Guid? marketId, string? mediaChannel, Guid? after,
        int scanLimit = DefaultScanLimit, CancellationToken cancellationToken = default, Guid[]? observationIds = null)
    {
        if (scanLimit is < 1 or > DefaultScanLimit) throw new ArgumentOutOfRangeException(nameof(scanLimit));
        var query = db.MarketBenchmarkObservations.AsNoTracking().AsQueryable();
        if (marketId.HasValue) query = query.Where(x => x.GeographicMarketId == marketId);
        if (observationIds is not null) query = query.Where(x => observationIds.Contains(x.Id));
        if (after.HasValue) query = query.Where(x => x.Id.CompareTo(after.Value) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(scanLimit + 1)
            .Select(x => new
            {
                Observation = x,
                MarketCode = x.GeographicMarket == null ? null : x.GeographicMarket.MarketCode,
                MarketCountry = x.GeographicMarket == null ? null : x.GeographicMarket.CountryCode,
                SourceName = x.ResearchSource == null ? null : x.ResearchSource.Name,
                SourceUrl = x.ResearchSource == null ? null : x.ResearchSource.SourceUrl,
                SourceApproved = x.ResearchSource != null && x.ResearchSource.IsApproved,
                Document = db.EconomicsResearchCandidates.Where(c => c.PromotedObservationId == x.Id)
                    .Select(c => c.RawPayloadJson).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var scanned = rows.Take(scanLimit).ToList();
        var items = new List<BenchmarkEvidenceItem>();
        foreach (var r in scanned)
        {
            var o = r.Observation;
            var profile = BenchmarkEvidenceProfile.Declares(r.Document) ? BenchmarkEvidenceProfile.Parse(r.Document!).Profile : null;
            if (mediaChannel is not null && profile?.MediaChannel != mediaChannel) continue;
            var missing = profile?.MissingForVerified(r.MarketCountry, o.NumericValue, o.RangeLow, o.RangeHigh)
                ?? ["NO_SUPPLIER_RESEARCH_DOCUMENT"];
            items.Add(new BenchmarkEvidenceItem(o.Id, o.GeographicMarketId, r.MarketCode, o.Metric, o.NumericValue, o.RangeLow, o.RangeHigh,
                o.CurrencyCode, Bliss.Domain.Commercial.Iso4217.TryExponent(o.CurrencyCode, out var exponent) ? exponent : null,
                o.PublicationDate, o.RetrievedAt, o.ConfidenceLevel, o.VerificationStatus, r.SourceName, r.SourceUrl, r.SourceApproved,
                profile, missing));
        }
        return new(items, scanned.Count, rows.Count > scanLimit ? scanned[^1].Observation.Id : null);
    }
}
