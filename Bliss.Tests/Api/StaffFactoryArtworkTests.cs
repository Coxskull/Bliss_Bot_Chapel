using System.Security.Claims;
using Bliss.Api.Controllers;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

public sealed class StaffFactoryArtworkTests
{
    private const string Authority = "https://issuer.example";
    private const string Id = "f63c329c-d45d-421b-a3f5-a02b0f842ccb";
    [Fact]
    public void Restricted_preview_allows_only_exact_staff_read_paths()
    {
        foreach (var path in new[] { "/api/internal/factory-artwork", "/api/internal/factory-artwork/" + Id + "/artwork", "/api/internal/factory-artwork/" + Id + "/branded" })
        {
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        }
        // Task 4: read-only preview list and exact MP4 by source digest; nothing else under previews, never POST.
        var mp4 = "/api/internal/factory-artwork/" + Id + "/previews/" + new string('c', 64) + ".mp4";
        foreach (var path in new[] { "/api/internal/factory-artwork/" + Id + "/previews", mp4 })
        {
            Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        }
        foreach (var path in new[] { "/api/internal/factory-artwork/" + Id + "/previews/" + new string('C', 64) + ".mp4",
                     "/api/internal/factory-artwork/" + Id + "/previews/" + new string('c', 63) + ".mp4",
                     "/api/internal/factory-artwork/" + Id + "/previews/" + new string('c', 64) + ".mov",
                     "/api/internal/factory-artwork/" + Id + "/previews/" + new string('c', 64) + ".mp4/x" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        foreach (var path in new[] { "/api/internal/factory-artwork/not-a-guid/artwork", "/api/internal/factory-artwork/" + Id + "/files", "/api/internal/factory-artwork/" + Id + "/branded/extra" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
    }
    [Theory]
    [InlineData("customer", true, 403)]
    [InlineData("staff", false, 403)]
    [InlineData("staff", true, 503)]
    public async Task Staff_only_and_missing_credential_fail_closed_without_network(string subject, bool enabled, int status)
    {
        var options = new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = true, Authority = Authority,
            StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = enabled,
            ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"] };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", subject), new Claim("roles", "bliss.operator", ClaimValueTypes.String, Authority, Authority)], "test", "name", "roles")) };
        var controller = new StaffFactoryArtworkController(options, new ConfigurationBuilder().Build())
        { ControllerContext = new ControllerContext { HttpContext = context } };
        var result = await controller.List(null, null, CancellationToken.None);
        Assert.Equal(status, result is ObjectResult o ? o.StatusCode : Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
        var image = await controller.Image(Guid.Parse(Id), "branded", CancellationToken.None);
        Assert.Equal(status, Assert.IsType<StatusCodeResult>(image).StatusCode);
    }

    // Exact Factory #485 alpha.owner-asset-previews/v1 shape (owner-ad-jobs.mjs previews()/requestPreview record field order).
    private const string Src = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string Vid = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string T = "6b2324319a305bebabb9b4c3b50548c4326d8db28dd1a10a17199b27fcdf2449";
    private static string Record(string extra = "") =>
        "{\"schema\":\"alpha.owner-asset-preview/v1\",\"parentJobId\":\"" + Id + "\",\"sourceKind\":\"PARENT_ARTWORK\",\"sourceSha256\":\"" + Src +
        "\",\"treatmentSha256\":\"" + T + "\",\"video\":{\"sha256\":\"" + Vid + "\",\"bytes\":45058,\"mediaType\":\"video/mp4\",\"width\":1080,\"height\":1920," +
        "\"codec\":\"h264\",\"pixelFormat\":\"yuv420p\",\"frameCount\":240,\"durationMilliseconds\":10000,\"framesPerSecond\":24,\"audio\":\"NONE\"}," +
        "\"requestedBy\":\"owner\",\"renderedAt\":\"2026-12-06T02:00:00.000Z\",\"purpose\":\"INTERNAL_PREVIEW\",\"orderFulfillment\":false," +
        "\"customerDeliverable\":false,\"custody\":\"PRIVATE\",\"release\":\"HELD\",\"providerCalls\":0" + extra + "}";
    private static string List(string previews, string rendering = "", string failed = "", string rights = "CLEARED_FOR_CLIENT") =>
        "{\"schema\":\"alpha.owner-asset-previews/v1\",\"jobId\":\"" + Id + "\",\"effectiveRights\":\"" + rights + "\",\"treatmentSha256\":\"" + T +
        "\",\"previews\":[" + previews + "],\"rendering\":[" + rendering + "],\"failed\":[" + failed + "],\"purpose\":\"INTERNAL_PREVIEW\"," +
        "\"release\":\"HELD\",\"transmission\":\"NOT_AUTHORIZED\",\"providerCalls\":0}";
    private static StaffFactoryArtworkController.PreviewList? Parse(string json, string? id = null) =>
        StaffFactoryArtworkController.ParsePreviews(System.Text.Json.JsonDocument.Parse(json).RootElement, Guid.Parse(id ?? Id));

    [Fact]
    public void Preview_records_must_be_exact_treatment_c_and_never_deliverable()
    {
        var ok = Parse(List(Record()))!;
        var p = Assert.Single(ok.Previews);
        Assert.Equal((Src, "PARENT_ARTWORK", Vid, 45058, "owner"), (p.SourceSha256, p.SourceKind, p.VideoSha256, p.Bytes, p.RequestedBy));
        Assert.Equal("CLEARED_FOR_CLIENT", ok.EffectiveRights);
        var pending = Parse(List("", "\"" + Src + "\""))!;
        Assert.Empty(pending.Previews); Assert.Equal(Src, Assert.Single(pending.Rendering));
        Assert.Null(Parse(List(Record()), Guid.NewGuid().ToString("D")));                      // another asset
        Assert.Null(Parse(List(Record() + "," + Record())));                                    // duplicate source
        Assert.Null(Parse(List(Record(), "\"" + Src + "\"")));                                 // completed and pending at once
        Assert.Null(Parse(List(Record(), rights: "PUBLIC")));
        Assert.Equal("RESTRICTED", Parse(List(Record(), rights: "RESTRICTED"))!.EffectiveRights);   // parsed, but never playable
        Assert.False(StaffFactoryArtworkController.PlayableRights("RESTRICTED"));
        Assert.False(StaffFactoryArtworkController.PlayableRights("UNREVIEWED"));
        Assert.True(StaffFactoryArtworkController.PlayableRights("INTERNAL_ONLY"));
        foreach (var (from, to) in new[]
        {
            ("\"width\":1080,\"height\":1920", "\"width\":1920,\"height\":1080"),
            ("\"frameCount\":240", "\"frameCount\":200"),
            ("\"framesPerSecond\":24", "\"framesPerSecond\":30"),
            ("\"audio\":\"NONE\"", "\"audio\":\"AAC\""),
            ("\"pixelFormat\":\"yuv420p\"", "\"pixelFormat\":\"yuv444p\""),
            ("\"orderFulfillment\":false", "\"orderFulfillment\":true"),
            ("\"customerDeliverable\":false", "\"customerDeliverable\":true"),
            ("\"custody\":\"PRIVATE\"", "\"custody\":\"PUBLIC\""),
            ("\"bytes\":45058", "\"bytes\":9000000"),
            ("\"sourceKind\":\"PARENT_ARTWORK\"", "\"sourceKind\":\"OTHER\""),
            ("\"renderedAt\":\"2026-12-06T02:00:00.000Z\"", "\"renderedAt\":\"soon\""),
        })
            Assert.Null(Parse(List(Record().Replace(from, to))));
        Assert.Null(Parse(List(Record(",\"extra\":1"))));
        foreach (var (from, to) in new[]
        {
            ("\"transmission\":\"NOT_AUTHORIZED\"", "\"transmission\":\"SENT\""),
            ("\"release\":\"HELD\",\"transmission\"", "\"release\":\"RELEASED\",\"transmission\""),
            ("\"providerCalls\":0}", "\"providerCalls\":1}"),
            ("\"treatmentSha256\":\"" + T + "\",\"previews\"", "\"treatmentSha256\":\"" + new string('0', 64) + "\",\"previews\""),
        })
            Assert.Null(Parse(List(Record()).Replace(from, to)));
    }

    [Fact]
    public void Preview_video_bytes_must_match_the_record_exactly()
    {
        var bytes = new byte[] { 0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4, 5, 6 };
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var record = new StaffFactoryArtworkController.Preview(Src, "PARENT_ARTWORK", sha, bytes.Length, "2026-12-06T02:00:00.000Z", "owner");
        Assert.True(StaffFactoryArtworkController.VerifyVideo(bytes, Src, "video/mp4", Src, record));
        Assert.False(StaffFactoryArtworkController.VerifyVideo(bytes, Vid, "video/mp4", Src, record));          // other source header
        Assert.False(StaffFactoryArtworkController.VerifyVideo(bytes, Src, "application/json", Src, record));
        Assert.False(StaffFactoryArtworkController.VerifyVideo(bytes, Src, "video/mp4", Src, record with { Bytes = 15 }));
        Assert.False(StaffFactoryArtworkController.VerifyVideo(bytes, Src, "video/mp4", Src, record with { VideoSha256 = Vid }));
        var notMp4 = (byte[])bytes.Clone(); notMp4[4] = (byte)'x';
        var notMp4Sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(notMp4)).ToLowerInvariant();
        Assert.False(StaffFactoryArtworkController.VerifyVideo(notMp4, Src, "video/mp4", Src, record with { VideoSha256 = notMp4Sha }));
    }

    [Theory]
    [InlineData("customer", true, 403)]
    [InlineData("staff", true, 503)]
    public async Task Preview_endpoints_are_staff_only_and_fail_closed_without_credential(string subject, bool enabled, int status)
    {
        var options = new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = true, Authority = Authority,
            StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = enabled,
            ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"] };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", subject), new Claim("roles", "bliss.operator", ClaimValueTypes.String, Authority, Authority)], "test", "name", "roles")) };
        var controller = new StaffFactoryArtworkController(options, new ConfigurationBuilder().Build())
        { ControllerContext = new ControllerContext { HttpContext = context } };
        Assert.Equal(status, Assert.IsType<StatusCodeResult>(await controller.Previews(Guid.Parse(Id), CancellationToken.None)).StatusCode);
        Assert.Equal(status, Assert.IsType<StatusCodeResult>(await controller.PreviewVideo(Guid.Parse(Id), Src + ".mp4", CancellationToken.None)).StatusCode);
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
    }
}
