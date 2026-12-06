using System.Text.RegularExpressions;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.AdvertisingRealEstate;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 6: the canonical slot hold ledger (holds + explicit releases, fail closed) and exact package geometry.
public sealed class InventoryHoldLedgerTests
{
    private static readonly Guid Slot = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid OfferA = Guid.Parse("88888888-8888-4888-8888-888888888888"), OfferB = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private static readonly DateTime T0 = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);

    internal static WeddingPlannerAuditEvent HoldRow(Guid slot, int generation, Guid offer, DateTime heldAt)
    {
        var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, offer, slot, generation, heldAt, heldAt + CommercialPlacementOffer.HoldDuration);
        return new() { Id = CommercialPlacementOffer.HoldId(slot, generation), Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "staff",
            Outcome = "HELD", RequestId = slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = heldAt };
    }
    internal static WeddingPlannerAuditEvent ReleaseRow(Guid slot, int generation, Guid offer, DateTime at, string reason = "ADVERTISER_WITHDREW")
    {
        var r = new InventoryHoldLedger.Release(InventoryHoldLedger.ReleaseSchema, CommercialPlacementOffer.HoldId(slot, generation), offer, slot, generation, at, reason);
        return new() { Id = InventoryHoldLedger.ReleaseId(slot, generation), Action = InventoryHoldLedger.ReleaseAction, ActorType = "OPERATOR", ActorLabel = "staff",
            Outcome = "RELEASED", RequestId = slot.ToString("N"), Detail = InventoryHoldLedger.ReleaseDetail(r), OccurredAt = at };
    }
    private static InventoryHoldLedger.Reading Eval(WeddingPlannerAuditEvent[] holds, WeddingPlannerAuditEvent[] releases, DateTime now) =>
        InventoryHoldLedger.Evaluate(Slot, holds, releases, now);

    [Fact]
    public void Holds_expire_or_are_released_and_only_the_newest_generation_can_be_active()
    {
        Assert.Equal(InventoryHoldLedger.State.Free, Eval([], [], T0).State);
        var g0 = HoldRow(Slot, 0, OfferA, T0);
        var held = Eval([g0], [], T0.AddHours(1));
        Assert.Equal((InventoryHoldLedger.State.Held, (Guid?)OfferA, 1), (held.State, held.Active?.OfferId, held.Generations));
        // Expiry at exactly 72 h ends the hold.
        Assert.Equal(InventoryHoldLedger.State.Free, Eval([g0], [], T0.AddHours(72)).State);
        Assert.Equal("EXPIRED", Eval([g0], [], T0.AddHours(72)).Entries[0].Status);
        // An explicit release ends it early and is reported with its reason.
        var released = Eval([g0], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(2))], T0.AddHours(3));
        Assert.Equal(InventoryHoldLedger.State.Free, released.State);
        Assert.Equal(("RELEASED", "ADVERTISER_WITHDREW"), (released.Entries[0].Status, released.Entries[0].Release!.Reason));
        // Re-hold by another offer after the release.
        var g1 = HoldRow(Slot, 1, OfferB, T0.AddHours(4));
        var again = Eval([g0, g1], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(2))], T0.AddHours(5));
        Assert.Equal((InventoryHoldLedger.State.Held, (Guid?)OfferB, 2), (again.State, again.Active?.OfferId, again.Generations));
        // Exhausted: every generation used and the last one ended.
        var all = Enumerable.Range(0, CommercialPlacementOffer.MaxHoldGenerations).Select(g => HoldRow(Slot, g, OfferA, T0.AddHours(73 * g))).ToArray();
        Assert.Equal(InventoryHoldLedger.State.Exhausted, Eval(all, [], T0.AddHours(73 * CommercialPlacementOffer.MaxHoldGenerations)).State);
    }

    [Fact]
    public void Any_inconsistent_ledger_fails_closed_as_held_by_nobody()
    {
        var g0 = HoldRow(Slot, 0, OfferA, T0);
        var cases = new (WeddingPlannerAuditEvent[] Holds, WeddingPlannerAuditEvent[] Releases, DateTime Now)[]
        {
            ([HoldRow(Slot, 1, OfferA, T0)], [], T0.AddHours(80)),                                             // generation gap
            ([g0, HoldRow(Slot, 0, OfferB, T0)], [], T0.AddHours(80)),                                          // duplicate generation
            ([g0], [ReleaseRow(Slot, 1, OfferA, T0.AddHours(1))], T0.AddHours(2)),                               // release of an unrecorded hold
            ([g0], [ReleaseRow(Slot, 0, OfferB, T0.AddHours(1))], T0.AddHours(2)),                               // release by another offer
            ([g0], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(80))], T0.AddHours(81)),                             // release after expiry
            ([g0], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(-1))], T0.AddHours(2)),                              // release before the hold
            ([g0, HoldRow(Slot, 1, OfferB, T0.AddHours(1))], [], T0.AddHours(2)),                               // newer hold while older still active
            ([g0], [new WeddingPlannerAuditEvent { Id = InventoryHoldLedger.ReleaseId(Slot, 0), Action = InventoryHoldLedger.ReleaseAction,
                ActorType = "OPERATOR", ActorLabel = "staff", Outcome = "RELEASED", RequestId = Slot.ToString("N"), Detail = "{}" }], T0.AddHours(2)), // unreadable
            ([new WeddingPlannerAuditEvent { Id = CommercialPlacementOffer.HoldId(Slot, 0), Action = CommercialPlacementOffer.HoldAction, Outcome = "HELD",
                RequestId = Slot.ToString("N"), Detail = "{\"schema\":\"x\"}" }], [], T0),                       // unreadable hold
        };
        foreach (var (holds, releases, now) in cases)
        {
            var r = Eval(holds, releases, now);
            Assert.Equal(InventoryHoldLedger.State.Invalid, r.State);
            Assert.Equal(Guid.Empty, r.Active!.OfferId);   // the sentinel blocks every new hold
        }
        Assert.Equal(InventoryHoldLedger.State.Invalid, Eval([g0], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(1), "BECAUSE")], T0.AddHours(2)).State);
    }

    private static WeddingPlannerAuditEvent RawHold(Guid slot, int generation, Guid offer, DateTime heldAt, DateTime expires)
    {
        var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, offer, slot, generation, heldAt, expires);
        return new() { Id = CommercialPlacementOffer.HoldId(slot, generation), Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "staff",
            Outcome = "HELD", RequestId = slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = heldAt };
    }

    [Fact]
    public void Exact_72_hour_utc_duration_boundary_chronology_and_no_future_records()
    {
        var g0 = HoldRow(Slot, 0, OfferA, T0);
        // Boundary: held one tick before expiry, free at exactly heldAt + 72 h.
        Assert.Equal(InventoryHoldLedger.State.Held, Eval([g0], [], T0.Add(CommercialPlacementOffer.HoldDuration).AddTicks(-1)).State);
        Assert.Equal(InventoryHoldLedger.State.Free, Eval([g0], [], T0.Add(CommercialPlacementOffer.HoldDuration)).State);
        // Sub-millisecond precision survives the stored record.
        var precise = T0.AddTicks(1234567);
        Assert.Equal(InventoryHoldLedger.State.Held, Eval([HoldRow(Slot, 0, OfferA, precise)], [], precise.AddHours(71)).State);
        foreach (var (holds, releases, now) in new (WeddingPlannerAuditEvent[], WeddingPlannerAuditEvent[], DateTime)[]
        {
            ([RawHold(Slot, 0, OfferA, T0, T0.AddHours(73))], [], T0.AddHours(1)),                                         // not exactly 72 h
            ([RawHold(Slot, 0, OfferA, T0, T0.AddHours(71))], [], T0.AddHours(1)),
            ([RawHold(Slot, 0, OfferA, DateTime.SpecifyKind(T0, DateTimeKind.Unspecified), DateTime.SpecifyKind(T0.AddHours(72), DateTimeKind.Unspecified))], [], T0.AddHours(1)), // not UTC
            ([HoldRow(Slot, 0, OfferA, T0.AddHours(5))], [], T0),                                                       // a future hold
            ([g0, HoldRow(Slot, 1, OfferB, T0.AddHours(71))], [], T0.AddHours(200)),                                    // overlaps the previous generation
            ([g0, HoldRow(Slot, 1, OfferB, T0.AddHours(2))], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(3))], T0.AddHours(200)), // starts before the release
            ([g0], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(5))], T0.AddHours(4)),                                     // a future release
        })
            Assert.Equal(InventoryHoldLedger.State.Invalid, Eval(holds, releases, now).State);
        // Back-to-back: a new generation exactly at the previous expiry or release instant is valid.
        Assert.Equal(InventoryHoldLedger.State.Held, Eval([g0, HoldRow(Slot, 1, OfferB, T0.AddHours(72))], [], T0.AddHours(73)).State);
        Assert.Equal(InventoryHoldLedger.State.Held, Eval([g0, HoldRow(Slot, 1, OfferB, T0.AddHours(3))], [ReleaseRow(Slot, 0, OfferA, T0.AddHours(3))], T0.AddHours(4)).State);
    }

    [Fact]
    public void Release_and_ledger_routes_are_exact_staff_routes()
    {
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer/hold/release"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/offer/hold/release"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/offer/hold/release")));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString("/api/internal/commercial-proposal/slot-ledger"), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString("/api/internal/commercial-proposal/slot-ledger"), staffCreativePreparationEnabled: true));
    }

    private static IReadOnlyDictionary<string, OwnerSlotGeometry> OwnerGeometry()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "alpha-prototypes"))) root = root.Parent;
        return OwnerGeometryFile.Read(File.ReadAllText(Path.Combine(root!.FullName, "assets", "alpha-prototypes", "OWNER-GEOMETRY.tsv")));
    }
    private static string Repo(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "frontend", "public"))) root = root.Parent;
        return Path.Combine([root!.FullName, .. parts]);
    }

    [Fact]
    public void Every_catalog_product_has_exact_non_overlapping_owner_geometry()
    {
        var geometry = OwnerGeometry();
        Assert.Equal(7, geometry.Count);
        var board = RealEstateCatalog.Board(geometry: geometry);
        var verified = board.Products.ToDictionary(p => p.ProductId, p => RealEstateCatalog.VerifyProductGeometry(p, geometry));
        Assert.All(verified.Values, v => Assert.Equal((RealEstateCatalog.GeometryVerified, (int?)1920, (int?)1080), (v.Status, v.CanvasWidth, v.CanvasHeight)));
        // Exact areas: left vertical 320x1080 + bottom remainder 1280x180; two side columns + two bottom halves; four 640x180 rectangles.
        Assert.Equal((576000, 2778, 1497600), (verified["ARE-P01"].AdvertisingArea!.Value, verified["ARE-P01"].CoverageBasisPoints!.Value, verified["ARE-P01"].UncoveredArea!.Value));
        Assert.Equal((921600, 4444), (verified["ARE-P02"].AdvertisingArea!.Value, verified["ARE-P02"].CoverageBasisPoints!.Value));
        Assert.Equal((460800, 2222), (verified["ARE-S01"].AdvertisingArea!.Value, verified["ARE-S01"].CoverageBasisPoints!.Value));
        Assert.Equal(verified["ARE-P01"].AdvertisingArea, verified["ARE-E01"].AdvertisingArea);

        var template = board.Products[0];
        // Overlap, a missing slot, a repeated slot, and mixed canvases are never verified.
        var overlapping = template with { ProductId = "X-OVERLAP", SlotIds = ["BOTTOM_FULL", "BOTTOM_LEFT"] };
        Assert.Equal(RealEstateCatalog.GeometryInvalid, RealEstateCatalog.VerifyProductGeometry(overlapping, geometry).Status);
        Assert.Equal(RealEstateCatalog.GeometryUnrecorded, RealEstateCatalog.VerifyProductGeometry(template, new Dictionary<string, OwnerSlotGeometry>
            { ["LEFT_VERTICAL"] = geometry["LEFT_VERTICAL"] }).Status);
        Assert.Equal(RealEstateCatalog.GeometryInvalid, RealEstateCatalog.VerifyProductGeometry(template with { SlotIds = ["LEFT_VERTICAL", "LEFT_VERTICAL"] }, geometry).Status);
        var mixed = new Dictionary<string, OwnerSlotGeometry>(geometry) { ["BOTTOM_FULL"] = geometry["BOTTOM_FULL"] with { CanvasWidth = 3840, CanvasHeight = 2160 } };
        Assert.Equal(RealEstateCatalog.GeometryInvalid, RealEstateCatalog.VerifyProductGeometry(template, mixed).Status);
        // The adapter never recomposes an overlapping product from stored geometry.
        var adapted = RealEstateCatalog.Adapt(overlapping, board.Slots, false);
        Assert.Equal(RealEstateCatalog.GeometryInvalid, adapted.Status);
        Assert.Equal("RECOMPOSED", RealEstateCatalog.Adapt(template, board.Slots, false).Status);
    }

    [Fact]
    public void Browser_layout_fixtures_match_the_server_podcast_geometry_exactly()
    {
        var js = File.ReadAllText(Repo("frontend", "public", "real-estate-showcase.js"));
        foreach (var count in new[] { 2, 4, 6 })
        {
            var spec = PodcastAdvertisingGeometry.Get(count);
            var block = Regex.Match(js, @"\n\s{4}" + count + @": \{(?<body>.*?)\n\s{4}\}", RegexOptions.Singleline).Groups["body"].Value;
            var p = Regex.Match(block, @"protected: \[(\d+), (\d+), (\d+), (\d+)\]").Groups;
            Assert.Equal((spec.ProtectedCreatorRegion.X, spec.ProtectedCreatorRegion.Y, spec.ProtectedCreatorRegion.Width, spec.ProtectedCreatorRegion.Height),
                (int.Parse(p[1].Value), int.Parse(p[2].Value), int.Parse(p[3].Value), int.Parse(p[4].Value)));
            var rects = Regex.Matches(block, @"\[""[A-Z_]+"", (\d+), (\d+), (\d+), (\d+),")
                .Select(m => (X: int.Parse(m.Groups[1].Value), Y: int.Parse(m.Groups[2].Value), W: int.Parse(m.Groups[3].Value), H: int.Parse(m.Groups[4].Value)))
                .OrderBy(r => r.Y).ThenBy(r => r.X).ToArray();
            Assert.Equal(spec.AdSlots.Select(s => (s.X, s.Y, s.Width, s.Height)).OrderBy(r => r.Y).ThenBy(r => r.X).ToArray(),
                rects.Select(r => (r.X, r.Y, r.W, r.H)).ToArray());
        }
    }
}
