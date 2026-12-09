using Bliss.Domain.Common;
using Bliss.Domain.Entities;
using Bliss.Domain.Rules;

namespace Bliss.Tests.Domain;

public sealed class DeterministicRuleEvaluatorTests
{
    private static readonly RuleDocument Rules = DeterministicRuleEvaluator.ParseDocument(Phase2Json);

    private const string Phase2Json = """
        {
          "minAudienceSize": 10000,
          "requireOpportunityMarketCountry": true,
          "requireLanguageOverlap": true,
          "prohibitedCategories": [ "Alcohol" ],
          "weights": { "geography": 0.4, "audienceSize": 0.3, "language": 0.3 }
        }
        """;

    [Fact]
    public void Matching_country_and_language_is_approved()
    {
        var result = DeterministicRuleEvaluator.Evaluate(
            Creator("BR", "Portuguese", 80000),
            Opportunity("BR", "Portuguese", "Creator Tools"),
            Rules);

        Assert.Equal(EntityStatuses.Approved, result.MatchStatus);
        Assert.Equal(1.0m, result.OverallScore);
        Assert.DoesNotContain(result.Checks, c => c.Result == EntityStatuses.Ineligible);
    }

    [Fact]
    public void Country_mismatch_is_geo_not_eligible_and_does_not_use_ai()
    {
        var result = DeterministicRuleEvaluator.Evaluate(
            Creator("PH", "English / Tagalog", 100000),
            Opportunity("BR", "Portuguese", "Creator Tools"),
            Rules);

        Assert.Equal(EntityStatuses.Ineligible, result.MatchStatus);
        var geo = result.Checks.Single(c => c.CheckType == "GEOGRAPHY");
        Assert.Equal(EligibilityReasonCodes.GeoNotEligible, geo.ReasonCode);
        Assert.Equal(0.0m, result.Scores.Single(s => s.ComponentName == "GEOGRAPHY").Score);
    }

    [Fact]
    public void Unknown_audience_is_review_required_not_zero()
    {
        var creator = Creator("PH", "English", audienceSize: null);
        Assert.Null(creator.AudienceSize);

        var result = DeterministicRuleEvaluator.Evaluate(
            creator,
            Opportunity("PH", "English", "Creator Tools"),
            Rules);

        Assert.Equal(EntityStatuses.ReviewRequired, result.MatchStatus);
        var audience = result.Checks.Single(c => c.CheckType == "AUDIENCE_SIZE");
        Assert.Equal(EligibilityReasonCodes.MinimumAudienceUnknown, audience.ReasonCode);
        Assert.Equal(0.5m, result.Scores.Single(s => s.ComponentName == "AUDIENCE_SIZE").Score);
        Assert.NotEqual(0m, result.Scores.Single(s => s.ComponentName == "AUDIENCE_SIZE").Score);
    }

    // AGM-015 T08: the rule reads a declared country/language the way the creator market map does, so a creator counted
    // as supply for a market is not silently discarded as ineligible; a tag/alias-only overlap is reviewed, never auto-passed.
    [Theory]
    [InlineData(" ph\t", "PH", "APPROVED", null)]
    [InlineData("ph", " PH ", "APPROVED", null)]
    [InlineData("PHL", "PH", "REVIEW_REQUIRED", EligibilityReasonCodes.GeoUnknown)]
    [InlineData("BR", "PH", "INELIGIBLE", EligibilityReasonCodes.GeoNotEligible)]
    public void Declared_country_is_read_with_the_registration_rule(string creatorCountry, string market, string expected, string? reason)
    {
        var geo = DeterministicRuleEvaluator.Evaluate(Creator(creatorCountry, "en", 80000), Opportunity(market, "en", "Creator Tools"), Rules)
            .Checks.Single(c => c.CheckType == "GEOGRAPHY");
        Assert.Equal((expected, reason), (geo.Result, geo.ReasonCode));
    }

    [Theory]
    [InlineData("en-PH", "en", "REVIEW_REQUIRED", EligibilityReasonCodes.LanguagePrimaryOverlapReview)]
    [InlineData("eng", "EN", "REVIEW_REQUIRED", EligibilityReasonCodes.LanguagePrimaryOverlapReview)]
    [InlineData("tgl / en_PH", "tl", "REVIEW_REQUIRED", EligibilityReasonCodes.LanguagePrimaryOverlapReview)]
    [InlineData("English / Tagalog", "Tagalog", "APPROVED", null)]
    [InlineData("es", "en", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("en-PH", "es-PH", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("-en", "_es", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("123-PH", "123-US", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("en--PH", "en", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("en-123456789", "en", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("en-!", "en", "INELIGIBLE", EligibilityReasonCodes.LanguageNotEligible)]
    [InlineData("en_PH", "eng", "REVIEW_REQUIRED", EligibilityReasonCodes.LanguagePrimaryOverlapReview)]
    public void Language_alias_or_region_overlap_is_reviewed_not_discarded(string creatorLanguage, string opportunityLanguage, string expected, string? reason)
    {
        var result = DeterministicRuleEvaluator.Evaluate(Creator("PH", creatorLanguage, 80000), Opportunity("PH", opportunityLanguage, "Creator Tools"), Rules);
        var language = result.Checks.Single(c => c.CheckType == "LANGUAGE");
        Assert.Equal((expected, reason), (language.Result, language.ReasonCode));
        if (expected == "REVIEW_REQUIRED") Assert.Equal(EntityStatuses.ReviewRequired, result.MatchStatus);
    }

    [Fact]
    public void Market_map_and_match_rule_share_one_declared_locale_reading()
    {
        Assert.Same(DeclaredLocale.LanguageAliases, Bliss.Api.Operations.CreatorMarketMap.LanguageAliases);
        foreach (var declared in new[] { " ph\t", "ph", "PHL", "", null, "P1" })
            Assert.Equal(DeclaredLocale.CanonicalCountry(declared), Bliss.Api.Operations.CreatorMarketMap.CanonicalCountry(declared));
        Assert.Equal("deterministic-rules/2.1.0", MatchEvaluationSnapshots.AlgorithmVersion);
    }

    [Fact]
    public void Missing_document_throws()
    {
        Assert.Throws<InvalidOperationException>(() => DeterministicRuleEvaluator.ParseDocument(null));
    }

    private static Creator Creator(string? country, string? language, int? audienceSize) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Eval",
        CountryCode = country,
        PrimaryLanguage = language,
        AudienceSize = audienceSize,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static AdvertiserOpportunity Opportunity(string market, string language, string category) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Opp",
        MarketCountryCode = market,
        Language = language,
        Category = category,
        Status = EntityStatuses.Active
    };
}
