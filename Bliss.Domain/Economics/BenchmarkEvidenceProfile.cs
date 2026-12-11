using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Domain.Economics;

// AGM-015 section 05 (AGM-BP-005/006/010): the evidence profile every advertising price benchmark carries, beyond its
// source URL/publisher, market, currency and price range (already stored): media channel, duration, price denominator,
// observation period, sample size when available, statistical uncertainty and calibration version. Reliability is the
// existing ConfidenceLevel. Fields are optional at staging (research arrives incrementally), but a benchmark can only be
// promoted as VERIFIED with a complete profile, so downstream pricing (which consumes VERIFIED evidence only) never
// prices from an under-described observation. Nothing here is a price; no benchmark is ever fabricated or defaulted.
public sealed record BenchmarkEvidenceProfile(
    string? MediaChannel, int? DurationSeconds, string? PriceDenominator, DateOnly? ObservationStart, DateOnly? ObservationEnd,
    int? SampleSize, string? UncertaintyKind, decimal? UncertaintyValue, string? CalibrationVersion)
{
    public static readonly string[] MediaChannels =
    [
        "RADIO", "TELEVISION", "MAGAZINE", "NEWSPAPER", "BILLBOARD", "OUT_OF_HOME", "PODCAST", "STREAMING", "DIGITAL_VIDEO",
        "CREATOR_SPONSORSHIP", "SOCIAL_MEDIA",
    ];

    // Channels sold by time, whose prices depend on advertisement duration (section 06).
    public static readonly string[] TimedChannels = ["RADIO", "TELEVISION", "PODCAST", "STREAMING", "DIGITAL_VIDEO", "CREATOR_SPONSORSHIP"];

    // What one unit of the stated price buys. CPM is PER_1000_ELIGIBLE_IMPRESSIONS.
    public static readonly string[] PriceDenominators =
        ["PER_1000_ELIGIBLE_IMPRESSIONS", "PER_PLACEMENT", "PER_SECOND", "PER_DAY", "PER_WEEK", "PER_MONTH"];

    // Periodic denominators price a span of time, not one advertisement, so they need no duration.
    private static readonly string[] PeriodDenominators = ["PER_DAY", "PER_WEEK", "PER_MONTH"];

    // NOT_REPORTED: the source states no uncertainty (recorded explicitly, never assumed zero). RANGE_ONLY: only the price
    // range expresses it. STANDARD_ERROR / CONFIDENCE_INTERVAL_95_HALF_WIDTH: UncertaintyValue carries it.
    public static readonly string[] UncertaintyKinds =
        ["NOT_REPORTED", "RANGE_ONLY", "STANDARD_ERROR", "CONFIDENCE_INTERVAL_95_HALF_WIDTH"];

    public const int MaximumDurationSeconds = 3600;
    public const int CalibrationVersionMaxLength = 64;

    public static BenchmarkEvidenceProfile Empty => new(null, null, null, null, null, null, null, null, null);

    /// <summary>Format errors in whatever was provided (empty when none). Missing fields are not errors here.</summary>
    public IReadOnlyList<string> FormatErrors()
    {
        var errors = new List<string>();
        if (MediaChannel is not null && !MediaChannels.Contains(MediaChannel, StringComparer.Ordinal)) errors.Add("MEDIA_CHANNEL_INVALID");
        if (DurationSeconds is < 1 or > MaximumDurationSeconds) errors.Add("DURATION_SECONDS_INVALID");
        if (PriceDenominator is not null && !PriceDenominators.Contains(PriceDenominator, StringComparer.Ordinal)) errors.Add("PRICE_DENOMINATOR_INVALID");
        if (ObservationStart is { } start && ObservationEnd is { } end && start > end) errors.Add("OBSERVATION_PERIOD_INVALID");
        if (ObservationStart is null != ObservationEnd is null) errors.Add("OBSERVATION_PERIOD_INCOMPLETE");
        if (SampleSize is < 1) errors.Add("SAMPLE_SIZE_INVALID");
        if (UncertaintyKind is not null && !UncertaintyKinds.Contains(UncertaintyKind, StringComparer.Ordinal)) errors.Add("UNCERTAINTY_KIND_INVALID");
        if (UncertaintyValue is < 0) errors.Add("UNCERTAINTY_VALUE_INVALID");
        if (UncertaintyValue is not null && UncertaintyKind is not ("STANDARD_ERROR" or "CONFIDENCE_INTERVAL_95_HALF_WIDTH"))
            errors.Add("UNCERTAINTY_VALUE_WITHOUT_STATISTIC");
        if (CalibrationVersion is { } v && (v.Length is 0 or > CalibrationVersionMaxLength || v.Any(char.IsControl) || v != v.Trim()))
            errors.Add("CALIBRATION_VERSION_INVALID");
        return errors;
    }

    /// <summary>What a VERIFIED benchmark still lacks (empty when complete). Requires a stated price, its currency, and
    /// an observation period that ended on or before retrieval.</summary>
    public IReadOnlyList<string> MissingForVerified(decimal? value, decimal? low, decimal? high, string? currencyCode, DateTime retrievedAt)
    {
        var missing = FormatErrors().ToList();
        if (MediaChannel is null) missing.Add("MEDIA_CHANNEL_REQUIRED");
        if (PriceDenominator is null) missing.Add("PRICE_DENOMINATOR_REQUIRED");
        if (DurationSeconds is null && MediaChannel is not null && TimedChannels.Contains(MediaChannel, StringComparer.Ordinal)
            && (PriceDenominator is null || !PeriodDenominators.Contains(PriceDenominator, StringComparer.Ordinal)))
            missing.Add("DURATION_SECONDS_REQUIRED");
        if (ObservationStart is null || ObservationEnd is null) missing.Add("OBSERVATION_PERIOD_REQUIRED");
        else if (ObservationEnd.Value > DateOnly.FromDateTime(retrievedAt)) missing.Add("OBSERVATION_AFTER_RETRIEVAL");
        if (UncertaintyKind is null) missing.Add("UNCERTAINTY_KIND_REQUIRED");
        else if (UncertaintyKind is "STANDARD_ERROR" or "CONFIDENCE_INTERVAL_95_HALF_WIDTH" && UncertaintyValue is null) missing.Add("UNCERTAINTY_VALUE_REQUIRED");
        else if (UncertaintyKind == "RANGE_ONLY" && (low is null || high is null)) missing.Add("PRICE_RANGE_REQUIRED_FOR_RANGE_ONLY");
        if (CalibrationVersion is null) missing.Add("CALIBRATION_VERSION_REQUIRED");
        if (value is null && (low is null || high is null)) missing.Add("PRICE_REQUIRED");
        if (low is { } l && high is { } h && l > h) missing.Add("PRICE_RANGE_INVALID");
        // Section 04: money identifies its currency AND minor-unit exponent, from the validated ISO 4217 table.
        if (!Bliss.Domain.Commercial.Iso4217.TryExponent(currencyCode, out _)) missing.Add("CURRENCY_REQUIRED");
        return missing.Distinct().ToList();
    }

    // ---- The canonical Supplier Research benchmark document (stored as the candidate's RawPayloadJson) ----

    public const string Schema = "alpha.supplier-research-benchmark/v1";

    private static readonly string[] DocumentKeys =
    [
        "schema", "sourceUrl", "publisher", "mediaChannel", "durationSeconds", "priceDenominator", "observationStart",
        "observationEnd", "sampleSize", "uncertaintyKind", "uncertaintyValue", "calibrationVersion", "currency", "value",
        "rangeLow", "rangeHigh", "notes",
    ];

    private static readonly Regex ExactDecimal = new(@"\A(0|[1-9][0-9]{0,11})(\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant);

    /// <summary>The values a canonical document declares about the benchmark itself, checked against the candidate's
    /// own columns at staging so the stored document and the stored row can never disagree.</summary>
    public sealed record DocumentFacts(string SourceUrl, string Publisher, string? Currency, decimal? Value, decimal? RangeLow, decimal? RangeHigh);

    /// <summary>True when the JSON declares the canonical schema (it is then validated strictly).</summary>
    public static bool Declares(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("schema", out var v)
                && v.ValueKind == JsonValueKind.String && v.GetString() == Schema;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Strict parse of a canonical document: exact key set, typed values, exact decimal strings (no binary
    /// floating point), ISO dates. Returns the profile and facts, or the reasons it is refused.</summary>
    public static (BenchmarkEvidenceProfile? Profile, DocumentFacts? Facts, IReadOnlyList<string> Errors) Parse(string json)
    {
        var errors = new List<string>();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return (null, null, ["DOCUMENT_NOT_JSON"]); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null, ["DOCUMENT_NOT_OBJECT"]);
            foreach (var p in root.EnumerateObject())
                if (!DocumentKeys.Contains(p.Name, StringComparer.Ordinal)) errors.Add("UNKNOWN_KEY:" + p.Name);
            string? Str(string name, int max)
            {
                if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.String) { errors.Add(name.ToUpperInvariant() + "_NOT_STRING"); return null; }
                var t = v.GetString()!;
                if (t.Length == 0 || t.Length > max || t.Any(char.IsControl) || t != t.Trim()) { errors.Add(name.ToUpperInvariant() + "_INVALID"); return null; }
                return t;
            }
            int? Int(string name)
            {
                if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n)) { errors.Add(name.ToUpperInvariant() + "_NOT_INTEGER"); return null; }
                return n;
            }
            decimal? Dec(string name)
            {
                var t = Str(name, 32);
                if (t is null) return null;
                if (!ExactDecimal.IsMatch(t)) { errors.Add(name.ToUpperInvariant() + "_NOT_EXACT_DECIMAL"); return null; }
                return decimal.Parse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            }
            DateOnly? Date(string name)
            {
                var t = Str(name, 10);
                if (t is null) return null;
                if (!DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                { errors.Add(name.ToUpperInvariant() + "_NOT_ISO_DATE"); return null; }
                return d;
            }
            if (Str("schema", 64) != Schema) errors.Add("SCHEMA_UNSUPPORTED");
            var url = Str("sourceUrl", 2048);
            var publisher = Str("publisher", 256);
            if (url is null) errors.Add("SOURCE_URL_REQUIRED");
            if (publisher is null) errors.Add("PUBLISHER_REQUIRED");
            _ = Str("notes", 1000);
            var profile = new BenchmarkEvidenceProfile(Str("mediaChannel", 32), Int("durationSeconds"), Str("priceDenominator", 40),
                Date("observationStart"), Date("observationEnd"), Int("sampleSize"), Str("uncertaintyKind", 40), Dec("uncertaintyValue"),
                Str("calibrationVersion", CalibrationVersionMaxLength));
            var facts = new DocumentFacts(url ?? "", publisher ?? "", Str("currency", 3), Dec("value"), Dec("rangeLow"), Dec("rangeHigh"));
            errors.AddRange(profile.FormatErrors());
            return errors.Count == 0 ? (profile, facts, []) : (null, null, errors.Distinct().ToList());
        }
    }
}

