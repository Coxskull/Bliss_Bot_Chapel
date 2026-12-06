using System.Text.Json;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.AdvertisingRealEstate;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 8: public read-only Advertising Real Estate catalog projection for Ask Alpha.
public sealed class PublicRealEstateCatalogTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static IReadOnlyDictionary<string, OwnerSlotGeometry> OwnerGeometry()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "alpha-prototypes"))) root = root.Parent;
        Assert.NotNull(root);
        return OwnerGeometryFile.Read(File.ReadAllText(Path.Combine(root!.FullName, "assets", "alpha-prototypes", "OWNER-GEOMETRY.tsv")));
    }
    private static JsonElement Project(IReadOnlyDictionary<string, OwnerSlotGeometry> geometry, CatalogBoard? board = null) =>
        JsonSerializer.SerializeToElement(PublicRealEstateCatalog.Project(board ?? RealEstateCatalog.Board(geometry: geometry), geometry,
            new DateTime(2026, 12, 6, 9, 30, 0, DateTimeKind.Utc)), Web);

    [Fact]
    public void Projection_is_exactly_the_catalog_products_with_verified_geometry_and_no_price_or_availability()
    {
        var geometry = OwnerGeometry();
        var body = Project(geometry);
        Assert.Equal(("alpha.advertising-real-estate-catalog/v1", "OK"), (body.GetProperty("schema").GetString(), body.GetProperty("status").GetString()));
        Assert.Equal(("INDIVIDUALLY_QUOTED_NO_PUBLIC_PRICE", "REQUIRES_REVIEW", false, 0),
            (body.GetProperty("pricing").GetString(), body.GetProperty("availability").GetString(),
             body.GetProperty("creatorIdentities").GetBoolean(), body.GetProperty("modelCalls").GetInt32()));
        var products = body.GetProperty("products").EnumerateArray().ToArray();
        var board = RealEstateCatalog.Board(geometry: geometry);
        Assert.Equal(board.Products.Select(p => p.ProductId), products.Select(p => p.GetProperty("productId").GetString()));
        foreach (var (p, expected) in products.Zip(board.Products))
        {
            Assert.Equal(expected.SlotIds, p.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("slotId").GetString()));
            Assert.Equal((expected.Tier, expected.MaximumAdvertisers, expected.Lifecycle, expected.Lifecycle == RealEstateCatalog.Active),
                (p.GetProperty("tier").GetString(), p.GetProperty("maximumAdvertisers").GetInt32(), p.GetProperty("lifecycle").GetString(),
                 p.GetProperty("offeredForSale").GetBoolean()));
            Assert.Equal(RealEstateCatalog.GeometryVerified, p.GetProperty("geometryStatus").GetString());
            // Exact owner rectangles.
            foreach (var s in p.GetProperty("slots").EnumerateArray())
            {
                var g = geometry[s.GetProperty("slotId").GetString()!];
                Assert.Equal((g.OriginX, g.OriginY, g.Width, g.Height),
                    (s.GetProperty("x").GetInt32(), s.GetProperty("y").GetInt32(), s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32()));
            }
        }
        Assert.Equal(new[] { 2778, 4444, 2222, 2778 }, products.Select(p => p.GetProperty("coverageBasisPoints").GetInt32()));
        // Never price, availability counts, identities, showcases, approval authority or delivery.
        var raw = body.GetRawText();
        foreach (var forbidden in new[] { "\"price", "\"amount", "\"available\"", "\"availableSlots", "\"creatorId\"", "\"showcase", "\"approvingAuthority",
                     "\"approvedOn", "\"deliveries", "\"creatorAuthorized", "\"economics\"" })
            Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
        foreach (var name in geometry.Values.Select(g => g.ApprovingAuthority).Where(a => a.Length > 3).Distinct())
            Assert.DoesNotContain(name, raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_geometry_is_reported_unrecorded_with_no_rectangles_and_unavailable_is_explicit()
    {
        var body = Project(new Dictionary<string, OwnerSlotGeometry>(StringComparer.Ordinal));
        foreach (var p in body.GetProperty("products").EnumerateArray())
        {
            Assert.Equal(RealEstateCatalog.GeometryUnrecorded, p.GetProperty("geometryStatus").GetString());
            Assert.Equal(JsonValueKind.Null, p.GetProperty("coverageBasisPoints").ValueKind);
            Assert.All(p.GetProperty("slots").EnumerateArray(), s => Assert.Equal(JsonValueKind.Null, s.GetProperty("width").ValueKind));
        }
        var unavailable = JsonSerializer.SerializeToElement(PublicRealEstateCatalog.Unavailable(DateTime.UtcNow), Web);
        Assert.Equal(("UNAVAILABLE", 0), (unavailable.GetProperty("status").GetString(), unavailable.GetProperty("products").GetArrayLength()));
        Assert.Equal("REQUIRES_REVIEW", unavailable.GetProperty("availability").GetString());
    }

    [Fact]
    public void Gate_allows_only_exact_public_reads()
    {
        foreach (var path in new[] { "/api/public/advertising-real-estate/catalog", "/services.html" })
        {
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)), path);
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("HEAD", new PathString(path)), path);
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path)), path);
        }
        foreach (var path in new[] { "/api/public/advertising-real-estate", "/api/public/advertising-real-estate/catalog/x", "/api/operations/blueprint",
                     "/api/public/advertising-real-estate/availability" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path)), path);
    }
}
