using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bliss.Domain.AdvertisingRealEstate;

/// <summary>
/// AGM-019 Task 6: compares the Factory's rendering geometry (alpha.advertising-real-estate-geometry/v1, Factory #508)
/// with Bliss's owner-approved OWNER-GEOMETRY.tsv and catalog products: version, canvas, all seven rectangles, the
/// creator-safe region, the configuration-to-product mapping and the file digest the Factory says it copied. The Factory's
/// stated source commit is reported, never verified. Geometry only: no stock, availability or price is read or implied.
/// </summary>
public static class GeometryParity
{
    public const string Match = "MATCH", Mismatch = "MISMATCH", ContractInvalid = "FACTORY_CONTRACT_INVALID", LocalUnavailable = "LOCAL_GEOMETRY_UNAVAILABLE";
    // Factory configuration name -> catalog product whose slots one brand occupies.
    public static readonly IReadOnlyDictionary<string, string> Configurations = new Dictionary<string, string>(StringComparer.Ordinal)
        { ["premium"] = "ARE-P01", ["split"] = "ARE-P02", ["entry"] = "ARE-S01" };

    public sealed record Result(string Status, IReadOnlyList<string> Differences, string? FactoryVersion, string? StatedCommit,
        string? LocalFileSha256, string? FactoryFileSha256, int ComparedSlots);

    private static readonly string[] TopKeys = ["availability", "canvasHeight", "canvasWidth", "configurations", "creatorSafe", "pricing", "providerCalls",
        "schema", "scope", "slots", "source", "sourceVerifiedByFactory", "version"];
    private static readonly string[] SlotKeys = ["area", "height", "originX", "originY", "slotId", "width"];
    private static readonly string[] RectKeys = ["height", "originX", "originY", "width"];
    private static readonly string[] SourceKeys = ["commit", "fileSha256", "path", "repository"];
    private static bool Keys(JsonElement e, string[] k) => e.ValueKind == JsonValueKind.Object
        && e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(k);
    private static string? S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? I(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    private static bool Hex(string? s, int length) => s is not null && s.Length == length && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static Result Compare(JsonElement factory, byte[]? localFile, IReadOnlyList<CatalogProduct>? products = null)
    {
        Result Invalid(string why) => new(ContractInvalid, [why], null, null, null, null, 0);
        if (!Keys(factory, TopKeys) || S(factory, "schema") != "alpha.advertising-real-estate-geometry/v1"
            || !factory.TryGetProperty("sourceVerifiedByFactory", out var verified) || verified.ValueKind != JsonValueKind.False
            || S(factory, "scope") != "GEOMETRY_ONLY" || S(factory, "availability") != "NOT_HELD_BY_FACTORY" || S(factory, "pricing") != "NOT_HELD_BY_FACTORY"
            || I(factory, "providerCalls") != 0 || S(factory, "version") is not { Length: > 0 and <= 40 } version
            || I(factory, "canvasWidth") is not int cw || I(factory, "canvasHeight") is not int ch || cw <= 0 || ch <= 0)
            return Invalid("The Factory geometry is not the exact alpha.advertising-real-estate-geometry/v1 shape.");
        var source = factory.GetProperty("source");
        if (!Keys(source, SourceKeys) || S(source, "repository") != "Coxskull/Bliss_Bot_Chapel" || S(source, "path") != "assets/alpha-prototypes/OWNER-GEOMETRY.tsv"
            || !Hex(S(source, "commit"), 40) || !Hex(S(source, "fileSha256"), 64))
            return Invalid("The Factory's stated geometry source is not the Bliss owner geometry file.");
        var factoryDigest = S(source, "fileSha256")!; var commit = S(source, "commit")!;
        var rects = new Dictionary<string, (int X, int Y, int W, int H)>(StringComparer.Ordinal);
        if (factory.GetProperty("slots") is not { ValueKind: JsonValueKind.Array } slotsJson || slotsJson.GetArrayLength() is < 1 or > 32)
            return Invalid("The Factory slot list is missing or out of bounds.");
        foreach (var x in slotsJson.EnumerateArray())
        {
            if (!Keys(x, SlotKeys) || S(x, "slotId") is not { Length: > 0 and <= 40 } id || I(x, "originX") is not int ox || I(x, "originY") is not int oy
                || I(x, "width") is not int w || I(x, "height") is not int h || I(x, "area") is not int area || (long)w * h != area || !rects.TryAdd(id, (ox, oy, w, h)))
                return Invalid("A Factory slot is malformed or repeated.");
        }
        var safeJson = factory.GetProperty("creatorSafe");
        if (!Keys(safeJson, RectKeys) || I(safeJson, "originX") is not int sx || I(safeJson, "originY") is not int sy || I(safeJson, "width") is not int sw || I(safeJson, "height") is not int sh)
            return Invalid("The Factory creator-safe region is malformed.");
        var configs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (factory.GetProperty("configurations") is not { ValueKind: JsonValueKind.Array } configJson) return Invalid("The Factory configurations are missing.");
        foreach (var c in configJson.EnumerateArray())
        {
            if (!Keys(c, ["configuration", "slotIds"]) || S(c, "configuration") is not { } name || c.GetProperty("slotIds").ValueKind != JsonValueKind.Array
                || !configs.TryAdd(name, c.GetProperty("slotIds").EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : "").ToArray()))
                return Invalid("A Factory configuration is malformed or repeated.");
        }

        if (localFile is null) return new(LocalUnavailable, ["The owner geometry file is not present on this host; nothing was compared."], version, commit, null, factoryDigest, 0);
        var localDigest = Convert.ToHexString(SHA256.HashData(localFile)).ToLowerInvariant();
        IReadOnlyDictionary<string, OwnerSlotGeometry> local;
        try { local = OwnerGeometryFile.Read(Encoding.UTF8.GetString(localFile)); }
        catch (Exception e) when (e is FormatException or InvalidOperationException or ArgumentException)
        { return new(LocalUnavailable, ["The owner geometry file on this host cannot be read; nothing was compared."], version, commit, localDigest, factoryDigest, 0); }

        var diff = new List<string>();
        if (localDigest != factoryDigest) diff.Add("File digest: the Factory copied " + factoryDigest[..12] + ", this host has " + localDigest[..12] + ".");
        foreach (var l in local.Values.Where(l => l.Version != version)) diff.Add(l.SlotId + ": version " + l.Version + " here, " + version + " at the Factory.");
        foreach (var l in local.Values.Where(l => l.CanvasWidth != cw || l.CanvasHeight != ch))
            diff.Add(l.SlotId + ": canvas " + l.CanvasWidth + "x" + l.CanvasHeight + " here, " + cw + "x" + ch + " at the Factory.");
        foreach (var id in local.Keys.Except(rects.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)) diff.Add(id + ": missing at the Factory.");
        foreach (var id in rects.Keys.Except(local.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)) diff.Add(id + ": not in the owner geometry.");
        foreach (var (id, r) in rects.Where(r => local.ContainsKey(r.Key)).OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var l = local[id];
            if ((l.OriginX, l.OriginY, l.Width, l.Height) != r)
                diff.Add(id + ": " + l.OriginX + "," + l.OriginY + " " + l.Width + "x" + l.Height + " here, " + r.X + "," + r.Y + " " + r.W + "x" + r.H + " at the Factory.");
        }
        // Creator-safe region: inside the canvas, touching no owner slot, and exactly the canvas area no slot covers.
        if (sx < 0 || sy < 0 || sw <= 0 || sh <= 0 || (long)sx + sw > cw || (long)sy + sh > ch)
            diff.Add("Creator-safe region lies outside the canvas.");
        else
        {
            if (local.Values.Any(l => l.OriginX < sx + sw && sx < l.OriginX + l.Width && l.OriginY < sy + sh && sy < l.OriginY + l.Height))
                diff.Add("Creator-safe region overlaps an owner slot.");
            if ((long)sw * sh != (long)cw * ch - UnionArea(local.Values.Select(l => (l.OriginX, l.OriginY, l.Width, l.Height)).ToArray()))
                diff.Add("Creator-safe region is not exactly the area no owner slot covers.");
        }
        products ??= RealEstateCatalog.Board(geometry: local).Products;
        foreach (var (name, productId) in Configurations)
        {
            var product = products.FirstOrDefault(p => p.ProductId == productId);
            if (!configs.TryGetValue(name, out var slotIds)) diff.Add("Configuration " + name + " (" + productId + "): missing at the Factory.");
            else if (product is null) diff.Add("Configuration " + name + ": catalog product " + productId + " is missing.");
            else if (!slotIds.ToHashSet(StringComparer.Ordinal).SetEquals(product.SlotIds) || slotIds.Length != product.SlotIds.Count)
                diff.Add("Configuration " + name + ": " + string.Join("+", slotIds) + " at the Factory, " + string.Join("+", product.SlotIds) + " for " + productId + ".");
        }
        foreach (var extra in configs.Keys.Except(Configurations.Keys, StringComparer.Ordinal)) diff.Add("Configuration " + extra + ": unknown to the catalog.");
        return new(diff.Count == 0 ? Match : Mismatch, diff, version, commit, localDigest, factoryDigest, rects.Count);
    }

    // Exact union area of axis-aligned rectangles (coordinate compression).
    public static long UnionArea(IReadOnlyList<(int X, int Y, int W, int H)> rects)
    {
        var xs = rects.SelectMany(r => new[] { r.X, r.X + r.W }).Distinct().Order().ToArray();
        var ys = rects.SelectMany(r => new[] { r.Y, r.Y + r.H }).Distinct().Order().ToArray();
        long total = 0;
        for (var i = 0; i + 1 < xs.Length; i++)
            for (var j = 0; j + 1 < ys.Length; j++)
                if (rects.Any(r => r.X <= xs[i] && xs[i + 1] <= r.X + r.W && r.Y <= ys[j] && ys[j + 1] <= r.Y + r.H))
                    total += (long)(xs[i + 1] - xs[i]) * (ys[j + 1] - ys[j]);
        return total;
    }
}
