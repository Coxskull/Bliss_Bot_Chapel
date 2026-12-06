using System.Text.Json;
using Bliss.Api.Runtime;
using Bliss.Domain.AdvertisingRealEstate;
using Microsoft.AspNetCore.Http;

namespace Bliss.Tests.Api;

// AGM-019 Task 6: Factory #508 rendering geometry (byte-exact realEstateGeometry() output at d21b5dd) compared with the
// Bliss owner geometry file and catalog. Geometry only; the Factory's stated commit is never treated as verified.
public sealed class GeometryParityTests
{
    private const string Factory = """{"schema":"alpha.advertising-real-estate-geometry/v1","version":"ARE-GEO-V1","canvasWidth":1920,"canvasHeight":1080,"slots":[{"slotId":"LEFT_VERTICAL","originX":0,"originY":0,"width":320,"height":1080,"area":345600},{"slotId":"RIGHT_VERTICAL","originX":1600,"originY":0,"width":320,"height":1080,"area":345600},{"slotId":"TOP_LEFT","originX":320,"originY":0,"width":640,"height":180,"area":115200},{"slotId":"TOP_RIGHT","originX":960,"originY":0,"width":640,"height":180,"area":115200},{"slotId":"BOTTOM_LEFT","originX":320,"originY":900,"width":640,"height":180,"area":115200},{"slotId":"BOTTOM_RIGHT","originX":960,"originY":900,"width":640,"height":180,"area":115200},{"slotId":"BOTTOM_FULL","originX":320,"originY":900,"width":1280,"height":180,"area":230400}],"creatorSafe":{"originX":320,"originY":180,"width":1280,"height":720},"configurations":[{"configuration":"premium","slotIds":["LEFT_VERTICAL","BOTTOM_FULL"]},{"configuration":"split","slotIds":["LEFT_VERTICAL","BOTTOM_LEFT","RIGHT_VERTICAL","BOTTOM_RIGHT"]},{"configuration":"entry","slotIds":["TOP_LEFT","TOP_RIGHT","BOTTOM_LEFT","BOTTOM_RIGHT"]}],"source":{"repository":"Coxskull/Bliss_Bot_Chapel","path":"assets/alpha-prototypes/OWNER-GEOMETRY.tsv","commit":"993c009ba9e296e0be81b9de8b21531a404e9a83","fileSha256":"bbe1520cc9aa919ba3d1421ec11fd371397209b7baa8382c5bd0891abdd1606e"},"sourceVerifiedByFactory":false,"scope":"GEOMETRY_ONLY","availability":"NOT_HELD_BY_FACTORY","pricing":"NOT_HELD_BY_FACTORY","providerCalls":0}""";
    private static byte[] OwnerFile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "alpha-prototypes"))) root = root.Parent;
        return File.ReadAllBytes(Path.Combine(root!.FullName, "assets", "alpha-prototypes", "OWNER-GEOMETRY.tsv"));
    }
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void The_deployed_Factory_geometry_matches_the_owner_file_catalog_and_creator_safe_region()
    {
        var r = GeometryParity.Compare(J(Factory), OwnerFile());
        Assert.Equal(GeometryParity.Match, r.Status);
        Assert.Empty(r.Differences);
        Assert.Equal((7, "ARE-GEO-V1", "bbe1520cc9aa919ba3d1421ec11fd371397209b7baa8382c5bd0891abdd1606e"), (r.ComparedSlots, r.FactoryVersion, r.LocalFileSha256));
        Assert.Equal(r.LocalFileSha256, r.FactoryFileSha256);
        Assert.Equal("993c009ba9e296e0be81b9de8b21531a404e9a83", r.StatedCommit);
        // The creator-safe region is exactly what the seven slots leave uncovered.
        Assert.Equal(1920L * 1080 - 1280 * 720, GeometryParity.UnionArea(new[] { (0, 0, 320, 1080), (1600, 0, 320, 1080), (320, 0, 640, 180), (960, 0, 640, 180),
            (320, 900, 640, 180), (960, 900, 640, 180), (320, 900, 1280, 180) }));
    }

    [Fact]
    public void Every_difference_is_reported_and_an_unavailable_side_is_never_a_match()
    {
        foreach (var (from, to, expected) in new[]
        {
            ("\"slotId\":\"TOP_LEFT\",\"originX\":320,\"originY\":0,\"width\":640,\"height\":180,\"area\":115200",
             "\"slotId\":\"TOP_LEFT\",\"originX\":320,\"originY\":0,\"width\":600,\"height\":180,\"area\":108000", "TOP_LEFT: 320,0 640x180 here"),
            ("\"creatorSafe\":{\"originX\":320,\"originY\":180,\"width\":1280,\"height\":720}",
             "\"creatorSafe\":{\"originX\":300,\"originY\":180,\"width\":1300,\"height\":720}", "Creator-safe region overlaps an owner slot"),
            ("\"version\":\"ARE-GEO-V1\"", "\"version\":\"ARE-GEO-V2\"", "version ARE-GEO-V1 here"),
            ("bbe1520cc9aa919ba3d1421ec11fd371397209b7baa8382c5bd0891abdd1606e", new string('0', 64), "File digest"),
            ("[\"LEFT_VERTICAL\",\"BOTTOM_FULL\"]", "[\"LEFT_VERTICAL\",\"BOTTOM_LEFT\"]", "Configuration premium"),
            ("\"canvasWidth\":1920", "\"canvasWidth\":3840", "canvas 1920x1080 here"),
        })
        {
            Assert.Contains(from, Factory);
            var r = GeometryParity.Compare(J(Factory.Replace(from, to)), OwnerFile());
            Assert.Equal(GeometryParity.Mismatch, r.Status);
            Assert.Contains(r.Differences, d => d.Contains(expected, StringComparison.Ordinal));
        }
        // A missing local file is unavailable, never a match.
        var absent = GeometryParity.Compare(J(Factory), null);
        Assert.Equal((GeometryParity.LocalUnavailable, 0), (absent.Status, absent.ComparedSlots));
        // A contract that claims verification, availability, pricing or another source is refused outright.
        foreach (var (from, to) in new[]
        {
            ("\"sourceVerifiedByFactory\":false", "\"sourceVerifiedByFactory\":true"),
            ("\"availability\":\"NOT_HELD_BY_FACTORY\"", "\"availability\":\"AVAILABLE\""),
            ("\"pricing\":\"NOT_HELD_BY_FACTORY\"", "\"pricing\":\"USD 100\""),
            ("\"path\":\"assets/alpha-prototypes/OWNER-GEOMETRY.tsv\"", "\"path\":\"elsewhere.tsv\""),
            ("\"providerCalls\":0", "\"providerCalls\":1"),
            ("\"area\":115200", "\"area\":1"),
        })
        {
            Assert.Contains(from, Factory);
            Assert.Equal(GeometryParity.ContractInvalid, GeometryParity.Compare(J(Factory.Replace(from, to)), OwnerFile()).Status);
        }
    }

    [Fact]
    public void Parity_route_is_an_exact_staff_gallery_get()
    {
        const string path = "/api/internal/factory-artwork/real-estate-geometry";
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
    }
}
