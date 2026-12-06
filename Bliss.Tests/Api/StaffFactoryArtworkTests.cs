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

    // Factory #507 alpha.owner-asset-quality/v1 as served to a non-owner channel (owner-ad-jobs.mjs quality(): rationale and
    // evidenceSha256 removed; field order as stored).
    private const string P = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Dv = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static string QReview(int seq, string subject, string kind, string decision, string codes, string at, string geo = "PASS", string extra = "") =>
        "{\"schema\":\"alpha.owner-asset-quality-review/v1\",\"sequence\":" + seq + ",\"parentJobId\":\"" + Id + "\",\"subjectKind\":\"" + kind +
        "\",\"subjectSha256\":\"" + subject + "\",\"decision\":\"" + decision + "\",\"customization\":\"PASS\",\"qualityParity\":\"PASS\",\"originality\":\"PASS\"," +
        "\"geographicAuthenticity\":\"" + geo + "\",\"criticalDefect\":false" + codes + ",\"reviewedBy\":\"owner\",\"assertion\":\"OWNER_CHANNEL_ASSERTION\"," +
        "\"reviewerPrincipal\":\"UNKNOWN\",\"independentVerification\":false,\"reviewVerifiedByFactory\":false,\"at\":\"" + at + "\",\"release\":\"HELD\",\"providerCalls\":0" + extra + "}";
    private static string Quality(string subjects, string reviews, int next) =>
        "{\"schema\":\"alpha.owner-asset-quality/v1\",\"jobId\":\"" + Id + "\",\"academyReference\":{\"referenceId\":\"ACA-006-V1\",\"sourceCommit\":\"a7d50f68\",\"referenceImagesSent\":false}," +
        "\"brandDnaBinding\":\"NOT_VERIFIED\",\"taxonomy\":{\"repository\":\"Coxskull/Bliss_Bot_Chapel\",\"path\":\"Bliss.Domain/CreativeAcademy/ReferenceLibrary.cs\",\"member\":\"DoNotProduce\",\"commit\":\"300c2c64cd04e245a5fc2a02503598ae95fe6bd9\",\"codesSha256\":\"58c9992a2f4e770efd31816049bc735db7b13f4060faaedb5f8a88e3e1121cc3\"},\"subjects\":[" + subjects + "],\"reviews\":[" + reviews + "],\"nextSequence\":" + next +
        ",\"reviewAuthority\":\"OWNER_CHANNEL_ASSERTION\",\"independentVerification\":false,\"reviewVerifiedByFactory\":false,\"release\":\"HELD\",\"transmission\":\"NOT_AUTHORIZED\",\"providerCalls\":0}";
    private static string Subject(string sha, string kind, string decision, int n, string? corrects = null) =>
        "{\"sha256\":\"" + sha + "\",\"kind\":\"" + kind + "\",\"decision\":\"" + decision + "\",\"reviews\":" + n + (kind == "CORRECTED_DERIVATIVE" ? ",\"correctsReview\":" + (corrects ?? "null") : "") + "}";
    private static StaffFactoryArtworkController.QualityView? Q(string json) =>
        StaffFactoryArtworkController.ParseQuality(System.Text.Json.JsonDocument.Parse(json).RootElement, Guid.Parse(Id));

    [Fact]
    public void Factory_quality_reviews_project_as_owner_assertions_with_exact_standing_decisions()
    {
        var r1 = QReview(1, P, "PARENT_ARTWORK", "REVISE", ",\"rejectionCodes\":[\"REFERENCE_TOO_SIMILAR\"]", "2026-12-06T02:40:00.000Z", geo: "FAIL");
        var r2 = QReview(2, Dv, "CORRECTED_DERIVATIVE", "PASS", "", "2026-12-06T02:50:00.000Z");
        var ok = Q(Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1) + "," + Subject(Dv, "CORRECTED_DERIVATIVE", "PASS", 1, "1"), r1 + "," + r2, 3))!;
        Assert.Equal("ACA-006-V1", ok.AcademyReferenceId);
        // The Factory's published taxonomy digest equals Bliss's own ACA-6 list.
        Assert.Equal("58c9992a2f4e770efd31816049bc735db7b13f4060faaedb5f8a88e3e1121cc3", StaffFactoryArtworkController.TaxonomyCodesSha256);
        Assert.Equal("300c2c64cd04e245a5fc2a02503598ae95fe6bd9", ok.TaxonomyCommit);
        var empty = Quality(Subject(P, "PARENT_ARTWORK", "NOT_REVIEWED", 0), "", 1);
        Assert.Null(Q(empty.Replace("58c9992a2f4e770efd31816049bc735db7b13f4060faaedb5f8a88e3e1121cc3", new string('0', 64))));   // taxonomy mismatch
        Assert.Null(Q(empty.Replace("\"member\":\"DoNotProduce\"", "\"member\":\"Other\"")));
        Assert.Null(Q(empty.Replace("300c2c64cd04e245a5fc2a02503598ae95fe6bd9", "HEAD")));
        Assert.Equal(new[] { ("REVISE", 1, (int?)null), ("PASS", 1, (int?)1) }, ok.Subjects.Select(x => (x.Decision, x.Reviews, x.CorrectsReview)));
        Assert.Equal(new[] { "REFERENCE_TOO_SIMILAR" }, ok.Reviews[0].RejectionCodes);
        // No reviews: NOT_REVIEWED, and a derivative imported before any review links to nothing.
        var none = Q(Quality(Subject(P, "PARENT_ARTWORK", "NOT_REVIEWED", 0) + "," + Subject(Dv, "CORRECTED_DERIVATIVE", "NOT_REVIEWED", 0), "", 1))!;
        Assert.All(none.Subjects, x => Assert.Equal("NOT_REVIEWED", x.Decision));
        foreach (var bad in new[]
        {
            Quality(Subject(P, "PARENT_ARTWORK", "PASS", 1), r1, 2),                                                       // standing decision misreported
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 2), r1, 2),                                                     // count misreported
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), r1, 3),                                                     // nextSequence
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), r1.Replace("\"sequence\":1", "\"sequence\":2"), 2),       // sequence gap
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), r1.Replace("\"reviewerPrincipal\":\"UNKNOWN\"", "\"reviewerPrincipal\":\"alice\""), 2),
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), r1.Replace("\"independentVerification\":false", "\"independentVerification\":true"), 2),
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), QReview(1, P, "PARENT_ARTWORK", "REVISE", ",\"rejectionCodes\":[\"REFERENCE_TOO_SIMILAR\"]",
                "2026-12-06T02:40:00.000Z", geo: "FAIL", extra: ",\"rationale\":\"private\""), 2),                         // owner-only field leaked
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), QReview(1, P, "PARENT_ARTWORK", "REVISE", "", "2026-12-06T02:40:00.000Z"), 2),   // REVISE without codes
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1), QReview(1, P, "PARENT_ARTWORK", "REVISE", ",\"rejectionCodes\":[\"NOT_A_CODE\"]", "2026-12-06T02:40:00.000Z"), 2),
            Quality(Subject(P, "PARENT_ARTWORK", "PASS", 1), QReview(1, P, "PARENT_ARTWORK", "PASS", "", "2026-12-06T02:40:00.000Z", geo: "FAIL"), 2), // PASS with a failed gate
            Quality(Subject(P, "PARENT_ARTWORK", "REVISE", 1) + "," + Subject(Dv, "CORRECTED_DERIVATIVE", "PASS", 1, "2"), r1 + "," + r2, 3),          // corrects a non-parent review
            Quality(Subject(Dv, "CORRECTED_DERIVATIVE", "NOT_REVIEWED", 0), "", 1),                                         // parent missing
        })
            Assert.Null(Q(bad));
        Assert.Null(Q(Quality(Subject(P, "PARENT_ARTWORK", "NOT_REVIEWED", 0), "", 1).Replace("\"brandDnaBinding\":\"NOT_VERIFIED\"", "\"brandDnaBinding\":\"VERIFIED\"")));
        Assert.Null(Q(Quality(Subject(P, "PARENT_ARTWORK", "NOT_REVIEWED", 0), "", 1).Replace("\"jobId\":\"" + Id, "\"jobId\":\"" + Guid.NewGuid())));
        // Exact staff GET route only.
        var path = "/api/internal/factory-artwork/" + Id + "/quality";
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST", new PathString(path), staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), staffCreativePreparationEnabled: true));
    }
}
