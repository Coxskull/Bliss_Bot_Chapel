using Bliss.Domain.AdvertisingRealEstate;

namespace Bliss.Api.Operations;

// AGM-019 Task 8: public, read-only projection of the Advertising Real Estate catalog for Ask Alpha (#04 "Ask Alpha
// commercial retrieval"). Exactly RealEstateCatalog.Board's products and configuration plus each product's exact
// owner-approved geometry status (VerifyProductGeometry). Deliberately absent: prices (every placement is quoted
// individually by Economics; there is no public price), availability or inventory counts (requires review; no private
// inventory is published), creator identities, showcase assets, approval authorities and delivery facts.
public static class PublicRealEstateCatalog
{
    public const string Schema = "alpha.advertising-real-estate-catalog/v1";
    public const string Pricing = "INDIVIDUALLY_QUOTED_NO_PUBLIC_PRICE";
    public const string Availability = "REQUIRES_REVIEW";

    public static object Project(CatalogBoard board, IReadOnlyDictionary<string, OwnerSlotGeometry> geometry, DateTime observedAtUtc)
    {
        var products = board.Products.Select(p =>
        {
            var g = RealEstateCatalog.VerifyProductGeometry(p, geometry);
            var verified = g.Status == RealEstateCatalog.GeometryVerified;
            return new
            {
                productId = p.ProductId, version = p.Version, tier = p.Tier, exclusivity = p.Exclusivity, maximumAdvertisers = p.MaximumAdvertisers,
                lifecycle = p.Lifecycle, offeredForSale = p.Lifecycle == RealEstateCatalog.Active, description = p.Notice,
                geometryStatus = g.Status, canvasWidth = g.CanvasWidth, canvasHeight = g.CanvasHeight,
                advertisingArea = g.AdvertisingArea, coverageBasisPoints = g.CoverageBasisPoints,
                // Exact rectangles only when the whole product verifies; otherwise none are shown (never partial or scaled).
                slots = p.SlotIds.Select(id => new
                {
                    slotId = id,
                    x = verified ? geometry[id].OriginX : (int?)null, y = verified ? geometry[id].OriginY : (int?)null,
                    width = verified ? geometry[id].Width : (int?)null, height = verified ? geometry[id].Height : (int?)null
                }).ToArray()
            };
        }).ToArray();
        return new
        {
            schema = Schema, status = "OK", observedAtUtc, products,
            pricing = Pricing, availability = Availability, booking = "NOT_AVAILABLE_FROM_THIS_CATALOG",
            creatorIdentities = false, modelCalls = 0,
            notice = "Catalog structure only. Each placement is priced individually through ALPHA's Economics review and confirmed with the advertiser; availability requires review. Nothing here books, reserves or prices a placement."
        };
    }

    public static object Unavailable(DateTime observedAtUtc) => new
    {
        schema = Schema, status = "UNAVAILABLE", observedAtUtc, products = Array.Empty<object>(),
        pricing = Pricing, availability = Availability, booking = "NOT_AVAILABLE_FROM_THIS_CATALOG", creatorIdentities = false, modelCalls = 0,
        notice = "The catalog could not be read; nothing is shown in its place."
    };
}
