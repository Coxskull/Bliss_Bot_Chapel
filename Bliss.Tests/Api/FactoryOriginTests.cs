using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

// P0 production release: production must be able to point every server-side Factory client at a production Factory
// without code changes, and a malformed value must fail closed rather than fall back to staging.
public sealed class FactoryOriginTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unset_keeps_the_existing_staging_origin(string? value) =>
        Assert.Equal(FactoryOrigin.StagingDefault, FactoryOrigin.Resolve(value).AbsoluteUri);

    // #575 8114144213: the production engine keeps the "-staging" host, so setting the origin to that same host is still
    // CONFIGURED; the label never infers an environment from the host name.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(FactoryOrigin.StagingDefault, true)]
    [InlineData("https://alpha-hf-factory-engine-staging.up.railway.app", true)]
    public void Configured_reflects_an_explicit_value_not_the_host_name(string? value, bool configured) =>
        Assert.Equal(configured, FactoryOrigin.IsConfigured(value));

    [Theory]
    [InlineData("https://factory.alphacreativecontent.com", "https://factory.alphacreativecontent.com/")]
    [InlineData("https://factory.alphacreativecontent.com/", "https://factory.alphacreativecontent.com/")]
    [InlineData(" https://alpha-factory-production.up.railway.app ", "https://alpha-factory-production.up.railway.app/")]
    public void A_production_https_origin_is_accepted_and_normalised(string value, string expected) =>
        Assert.Equal(expected, FactoryOrigin.Resolve(value).AbsoluteUri);

    [Theory]
    [InlineData("http://factory.alphacreativecontent.com")]
    [InlineData("https://factory.alphacreativecontent.com/owner/")]
    [InlineData("https://factory.alphacreativecontent.com:8443")]
    [InlineData("https://factory.alphacreativecontent.com/?x=1")]
    [InlineData("https://user:pass@factory.alphacreativecontent.com")]
    [InlineData("https://localhost")]
    [InlineData("https://10.0.0.5")]
    [InlineData("factory.alphacreativecontent.com")]
    [InlineData("not a url")]
    public void A_malformed_origin_fails_closed_instead_of_falling_back(string value) =>
        Assert.Throws<InvalidOperationException>(() => FactoryOrigin.Resolve(value));

    [Fact]
    public void Routes_are_joined_under_the_origin_without_changing_them()
    {
        var origin = FactoryOrigin.Resolve("https://factory.alphacreativecontent.com");
        Assert.Equal("https://factory.alphacreativecontent.com/owner/engineering-execution/readiness",
            new Uri(origin, "owner/engineering-execution/readiness").AbsoluteUri);
        Assert.Equal("https://factory.alphacreativecontent.com/internal/bliss/held-creative-jobs",
            new Uri(origin, "internal/bliss/held-creative-jobs").AbsoluteUri);
    }

    [Fact]
    public void No_server_side_Factory_client_hard_codes_the_staging_host_any_more()
    {
        var api = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Bliss.Api"));
        Assert.True(Directory.Exists(api), api);
        var offenders = Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !f.EndsWith("FactoryOrigin.cs", StringComparison.Ordinal)
                && File.ReadAllText(f).Contains("alpha-hf-factory-engine-staging", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(api, f)).ToList();
        Assert.Empty(offenders);
    }
}
