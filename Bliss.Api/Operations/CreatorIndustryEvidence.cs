using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// Evidence-backed creator industry classification (migration 20261205010000). Staff record a reviewed
// industry for a VERIFIED creator (optionally one of its content items) with an evidence reference and
// digest; reviewer and time are stored; revocation is one-time. No inference, no backfill: a creator
// without active evidence has industry fit NOT_EVIDENCED. OTHER is never a positive fit.
public static class CreatorIndustryEvidenceStore
{
    public const string Table = "CreatorIndustryEvidence";
    public static readonly IReadOnlySet<string> Industries = new HashSet<string>(StringComparer.Ordinal)
        { "HOTEL", "RESTAURANT_CAFE", "BEAUTY_SPA", "FITNESS", "EDUCATION", "AUTO", "SOFTWARE", "MALL", "RETAIL" };

    // Settable classes: EF raw SQL maps unmapped result types by property name.
    public sealed class Record
    {
        public Guid Id { get; set; } public Guid CreatorId { get; set; } public Guid? ContentItemId { get; set; }
        public string Industry { get; set; } = ""; public string EvidenceReference { get; set; } = ""; public string EvidenceSha256 { get; set; } = "";
        public string ReviewerSubject { get; set; } = ""; public DateTime ReviewedAt { get; set; } public DateTime? RevokedAt { get; set; }
        public string? RevokedBy { get; set; } public string? RevocationReason { get; set; }
    }
    public sealed class Candidate
    {
        public Guid CreatorId { get; set; } public string Name { get; set; } = ""; public string? PrimaryLanguage { get; set; } public int AvailableSlots { get; set; }
    }

    public static string? Validate(string? industry, string? reference, string? sha256)
    {
        if (industry is null || !Industries.Contains(industry)) return "INDUSTRY_NOT_ALLOWED";
        if (reference is null || reference.Trim().Length is 0 or > 300 || reference.Any(char.IsControl)) return "EVIDENCE_REFERENCE_INVALID";
        if (sha256 is not { Length: 64 } || !sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return "EVIDENCE_DIGEST_INVALID";
        return null;
    }

    public static async Task<bool> SchemaPresent(BlissDbContext db, CancellationToken ct) =>
        await db.Database.SqlQuery<bool>($"""SELECT to_regclass('"CreatorIndustryEvidence"') IS NOT NULL AS "Value" """).SingleAsync(ct);

    public sealed class SlotRow
    {
        public Guid CreatorId { get; set; } public string Name { get; set; } = ""; public string? PrimaryLanguage { get; set; } public Guid SlotId { get; set; }
        public string? Country { get; set; }
    }

    // Verified creators in a market with effectively available inventory (IsAvailable and placeable per the canonical
    // hold ledger, Task 6) AND active evidence for the industry, ranked by those slots before the cap (limit + 1 detects
    // more). Content-scoped evidence counts only that content item's slots; creator-wide evidence counts all of them.
    // Over the slot bound the read fails (callers report unknown, never a partial ranking).
    public static async Task<List<Candidate>> RankedAsync(BlissDbContext db, string market, string industry, int limit, CancellationToken ct,
        DateTime? now = null)
    {
        var bound = CommercialPlacementOffer.MaxLedgerSlots;
        var rows = await db.Database.SqlQuery<SlotRow>($"""
            SELECT DISTINCT c."Id" AS "CreatorId", c."Name" AS "Name", c."PrimaryLanguage" AS "PrimaryLanguage", s."Id" AS "SlotId", c."CountryCode" AS "Country"
            FROM "Creators" c
            JOIN "CreatorIndustryEvidence" e ON e."CreatorId" = c."Id" AND e."Industry" = {industry} AND e."RevokedAt" IS NULL
            JOIN "ContentItems" i ON i."CreatorId" = c."Id" AND (e."ContentItemId" IS NULL OR e."ContentItemId" = i."Id")
            JOIN "AdInventorySlots" s ON s."ContentItemId" = i."Id" AND s."IsAvailable"
                AND NOT EXISTS (SELECT 1 FROM "CampaignPlacements" p WHERE p."AdInventorySlotId" = s."Id" AND p."Status" = 'PLANNED')
            WHERE c."AuthorityStatus" = 'VERIFIED' AND strpos(upper(c."CountryCode"), {market}) > 0
            ORDER BY c."Id", s."Id"
            LIMIT {bound + 1}
            """).ToListAsync(ct);
        if (rows.Count > bound) throw new InvalidOperationException("Inventory ledger bound exceeded.");
        // AGM-015 T07: the SQL filter is a superset; the declared market is classified by the one rule the market map and
        // research-lead supply use (CreatorMarketMap.CanonicalCountry), so " ph " counts as PH here too.
        rows = rows.Where(r => CreatorMarketMap.CanonicalCountry(r.Country) == market).ToList();
        var states = await CommercialPlacementOffer.LedgerStates(db, rows.Select(r => r.SlotId).Distinct().ToArray(), now ?? DateTime.UtcNow, ct);
        return rows.Where(r => InventoryHoldLedger.Available(states[r.SlotId]))
            .GroupBy(r => (r.CreatorId, r.Name, r.PrimaryLanguage))
            .Select(g => new Candidate { CreatorId = g.Key.CreatorId, Name = g.Key.Name, PrimaryLanguage = g.Key.PrimaryLanguage, AvailableSlots = g.Select(r => r.SlotId).Distinct().Count() })
            .OrderByDescending(c => c.AvailableSlots).ThenBy(c => c.CreatorId).Take(limit + 1).ToList();
    }
}
