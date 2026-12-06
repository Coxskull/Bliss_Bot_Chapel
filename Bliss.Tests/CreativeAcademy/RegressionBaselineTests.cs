using Bliss.Domain.CreativeAcademy;

namespace Bliss.Tests.Academy;

public sealed class RegressionBaselineTests
{
    private static AcademyReferenceRecord Reference(string id, string lifecycle = "ACTIVE", bool present = true) =>
        new(id, 1, "niche", "Niche", id + ".jpeg", lifecycle, "UPLOADED", present, "learn", "do not copy");

    private static string Row(string brief, string reference, string status = "ACCEPTED", string on = "2026-12-05", string authority = "Owner") =>
        string.Join('\t', brief, reference, status, on, authority, "note");

    private static string Tsv(params string[] rows) =>
        "briefId\tbaselineReference\tstatus\tacceptedOn\tapprovingAuthority\tnote\n" + string.Join("\n", rows) + "\n";

    [Fact]
    public void Only_accepted_dated_authorized_rows_naming_an_active_present_reference_become_baselines()
    {
        var refs = new[] { Reference("ACA-001-V1"), Reference("ACA-010-V1"), Reference("ACA-020-V1", "CANDIDATE"), Reference("ACA-030-V1", present: false) };
        var parsed = ReferenceLibrary.ParseRegressionBaselines(Tsv(
            Row("RQ-01", "ACA-001-V1"),
            Row("RQ-02", "ACA-010-V1", status: "PROPOSED"),
            Row("RQ-03", "ACA-020-V1"),
            Row("RQ-04", "ACA-030-V1"),
            Row("RQ-05", "ACA-999-V1"),
            Row("RQ-06", "ACA-010-V1", on: ""),
            Row("RQ-07", "ACA-010-V1", on: "05/12/2026"),
            Row("RQ-08", "ACA-010-V1", authority: ""),
            Row("RQ-99", "ACA-010-V1"),
            Row("RQ-09", "ACA-010-V1"), Row("RQ-09", "ACA-001-V1")), refs);
        Assert.Equal(new Dictionary<string, string> { ["RQ-01"] = "ACA-001-V1" }, parsed);
        Assert.Empty(ReferenceLibrary.ParseRegressionBaselines(null, refs));
        Assert.Empty(ReferenceLibrary.ParseRegressionBaselines("", refs));
    }

    [Fact]
    public void Suite_reports_partial_or_recorded_baselines_but_never_passes_without_a_comparison()
    {
        Assert.Equal("BASELINE_NOT_RECORDED", ReferenceLibrary.ReadRegression(new Dictionary<string, string>()).Status);
        var partial = ReferenceLibrary.ReadRegression(new Dictionary<string, string> { ["RQ-01"] = "ACA-001-V1" });
        Assert.Equal("BASELINE_PARTIAL", partial.Status);
        Assert.False(partial.Passed);
        Assert.Equal("ACA-001-V1", partial.Cases.Single(x => x.BriefId == "RQ-01").BaselineAsset);
        Assert.Equal("NOT_COMPARED", partial.Cases.Single(x => x.BriefId == "RQ-01").LatestRun);
        Assert.Contains("1 of 12", partial.Notice);
        var all = ReferenceLibrary.ReadRegression(ReferenceLibrary.RegressionBriefs
            .ToDictionary(b => b.Split(' ', 2)[0], _ => "ACA-001-V1"));
        Assert.Equal("BASELINE_RECORDED_NOT_COMPARED", all.Status);
        Assert.False(all.Passed);
        Assert.All(all.Cases, item => Assert.False(item.Passed));
    }

    [Fact]
    public void Repository_baseline_file_proposes_one_active_reference_per_brief_and_accepts_none()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "alpha-prototypes"))) root = root.Parent;
        Assert.NotNull(root);
        var prototypes = Path.Combine(root!.FullName, "assets", "alpha-prototypes");
        var manifest = System.IO.File.ReadAllText(Path.Combine(prototypes, "creative-academy", "MANIFEST.tsv"));
        var references = ReferenceLibrary.ParseManifest(manifest, _ => true);
        var text = System.IO.File.ReadAllText(Path.Combine(prototypes, "OWNER-REGRESSION-BASELINES.tsv"));
        var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => x.Split('\t')).ToArray();
        Assert.Equal(ReferenceLibrary.RegressionBriefs.Select(b => b.Split(' ', 2)[0]), rows.Select(r => r[0]));
        Assert.All(rows, r => Assert.Equal("PROPOSED", r[2]));
        Assert.All(rows, r => Assert.Contains(references, x => x.ReferenceId == r[1] && x.Lifecycle == ReferenceLibrary.Active));
        // Proposals alone never record a baseline.
        Assert.Empty(ReferenceLibrary.ParseRegressionBaselines(text, references));
    }

    [Fact]
    public void Both_production_images_package_explicit_baseline_and_geometry_files_at_the_prototype_root()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "alpha-prototypes"))) root = root.Parent;
        Assert.NotNull(root);
        foreach (var name in new[] { "Dockerfile.railway", "Dockerfile" })
        {
            var docker = System.IO.File.ReadAllText(Path.Combine(root!.FullName, name));
            // BlueprintPhaseService.PrototypeRoot resolves <content root>/assets/alpha-prototypes; /app/publish becomes /app.
            Assert.Contains("install -m 0644 /src/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv /app/publish/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv", docker);
            Assert.Contains("cmp /src/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv /app/publish/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv", docker);
            // Task 6 parity requires the exact owner geometry file, but not unrelated authority files.
            Assert.Contains("install -m 0644 /src/assets/alpha-prototypes/OWNER-GEOMETRY.tsv /app/publish/assets/alpha-prototypes/OWNER-GEOMETRY.tsv", docker);
            Assert.Contains("cmp /src/assets/alpha-prototypes/OWNER-GEOMETRY.tsv /app/publish/assets/alpha-prototypes/OWNER-GEOMETRY.tsv", docker);
            foreach (var other in new[] { "OWNER-AUTHORIZATION.tsv", "OWNER-NEEDS.tsv" })
                Assert.DoesNotContain(other, docker);
        }
        var design = System.IO.File.ReadAllText(Path.Combine(root!.FullName, "docs", "commercial", "STARTER-PAID-ARTWORK-REGENERATION-DESIGN.md"));
        Assert.Contains("four paid image generations per order at most", design);
        Assert.DoesNotContain("at most three", design);
    }
}
