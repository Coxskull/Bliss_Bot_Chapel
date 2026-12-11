using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bliss.Domain.Economics;

// AGM-015 section 05 (AGM-BP-005/006/010): the canonical Supplier Research benchmark document, stored as the staged
// research candidate's raw payload. It is lossless for real source observations: the source's own denominator (unit,
// count and window, e.g. first-30-day downloads, estimated readership or source-defined impressions, never relabelled as
// eligible impressions), mixed formats, the source's own geography (unknown stays null, never the research run's
// market), dates with their stated precision, currency with how it was established, and the preserved evidence excerpt
// with its digest. Nothing here is a price or a quote: a benchmark becomes VERIFIED only through an independent staff
// review in Bliss, and is never fabricated, defaulted or pooled.
public sealed record BenchmarkEvidenceProfile(
    string Metric, string? CountryCode, string? SourceMarket, string MediaChannel, int? DurationSeconds,
    BenchmarkDenominator Denominator, string? Currency, string CurrencyBasis, BenchmarkDate? PublicationDate,
    BenchmarkDate? BenchmarkAsOf, DateOnly ObservedDate, int? SampleSize, string Reliability, string? UncertaintyKind,
    decimal? UncertaintyValue, string? UncertaintyNote, string? CalibrationVersion, string CaptureSha256, string? CaptureReference, string ExcerptSha256,
    string Evidence, string? Limitations)
{
    public const string Schema = "alpha.supplier-research-benchmark/v1";

    public static readonly string[] MediaChannels =
    [
        "RADIO", "TELEVISION", "BROADCAST_TV", "CABLE_TV", "MAGAZINE", "NEWSPAPER", "PRINT_MIXED", "BILLBOARD", "OUT_OF_HOME",
        "OOH_MIXED", "PODCAST", "PODCAST_HOST_READ", "PODCAST_UNSPECIFIED", "RADIO_PODCAST_MIXED", "STREAMING", "DIGITAL_VIDEO",
        "DIGITAL_VIDEO_STREAMING_MIXED", "CREATOR_SPONSORSHIP", "SOCIAL_MEDIA", "MIXED_SOURCE_DEFINED", "RADIO_APP_DISPLAY",
    ];

    // Channels sold by time, whose prices depend on advertisement duration (section 06).
    public static readonly string[] TimedChannels =
    [
        "RADIO", "TELEVISION", "BROADCAST_TV", "CABLE_TV", "PODCAST", "PODCAST_HOST_READ", "PODCAST_UNSPECIFIED",
        "RADIO_PODCAST_MIXED", "STREAMING", "DIGITAL_VIDEO", "DIGITAL_VIDEO_STREAMING_MIXED", "CREATOR_SPONSORSHIP",
    ];

    // What `count` units of the stated price buy. Exposure units are kept exactly as the source defines them.
    public static readonly string[] DenominatorUnits =
    [
        "ELIGIBLE_IMPRESSIONS", "IMPRESSIONS_SOURCE_DEFINED", "DOWNLOADS", "READERSHIP_ESTIMATED", "MIXED_SOURCE_DEFINED",
        "SPOTS", "PLACEMENT", "SECOND", "DAY", "WEEK", "MONTH",
    ];

    private static readonly string[] PeriodUnits = ["DAY", "WEEK", "MONTH"];
    public static readonly string[] CurrencyBases = ["PUBLISHER_EXPLICIT", "CONTEXT_INFERRED", "UNKNOWN"];
    public static readonly string[] Reliabilities =
        ["PUBLISHER_STATED_PRICE", "PUBLISHER_REPORTED_RANGE", "SECONDARY_ESTIMATE", "PRIMARY_PUBLISHED_TARIFF", "PRIMARY_HISTORICAL_TARIFF"];
    // Factory caps provenance at 32 KiB as compact JSON; jsonb storage adds whitespace, so Bliss allows twice that on readback.
    public const int ProvenanceMaxBytes = 65536;

    // NOT_REPORTED: the source states none (recorded explicitly, never assumed zero). RANGE_ONLY: only the price range
    // expresses it. The statistic kinds carry UncertaintyValue in the price's own currency and denominator.
    public static readonly string[] UncertaintyKinds = ["NOT_REPORTED", "RANGE_ONLY", "STANDARD_ERROR", "CONFIDENCE_INTERVAL_95_HALF_WIDTH"];
    private static readonly string[] Statistics = ["STANDARD_ERROR", "CONFIDENCE_INTERVAL_95_HALF_WIDTH"];

    private static readonly string[] DocumentKeys =
    [
        "schema", "metric", "sourceUrl", "publisher", "publicationDate", "benchmarkAsOf", "observedDate", "captureSha256", "captureReference", "excerpt",
        "excerptSha256", "evidence", "countryCode", "sourceMarket", "mediaChannel", "durationSeconds", "denominator", "currency",
        "currencyBasis", "value", "rangeLow", "rangeHigh", "sampleSize", "reliability", "uncertaintyKind", "uncertaintyValue",
        "uncertaintyNote", "calibrationVersion", "limitations", "provenance",
    ];

    private static readonly Regex ExactDecimal = new(@"\A(0|[1-9][0-9]{0,11})(\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Hex = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Country = new(@"\A[A-Z]{2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EvidenceNumber = new(@"[0-9][0-9,]*(\.[0-9]+)?", RegexOptions.CultureInvariant);

    /// <summary>The benchmark's own values, compared with the candidate row at staging so the two cannot disagree.</summary>
    public sealed record DocumentFacts(string SourceUrl, string Publisher, string? Currency, decimal? Value, decimal? RangeLow, decimal? RangeHigh);

    /// <summary>What a VERIFIED benchmark still lacks for a run in the given market (empty when complete).</summary>
    public IReadOnlyList<string> MissingForVerified(string? marketCountryCode, decimal? value, decimal? low, decimal? high)
    {
        var missing = new List<string>();
        if (CountryCode is null) missing.Add("GEOGRAPHY_UNKNOWN");
        else if (!string.Equals(CountryCode, marketCountryCode, StringComparison.Ordinal)) missing.Add("GEOGRAPHY_MISMATCH");
        // Section 04: money identifies its currency AND minor-unit exponent, from the validated ISO 4217 table.
        if (!Bliss.Domain.Commercial.Iso4217.TryExponent(Currency, out _)) missing.Add("CURRENCY_REQUIRED");
        if (CurrencyBasis != "PUBLISHER_EXPLICIT") missing.Add("CURRENCY_NOT_PUBLISHER_EXPLICIT");
        if (DurationSeconds is null && TimedChannels.Contains(MediaChannel, StringComparer.Ordinal)
            && !PeriodUnits.Contains(Denominator.Unit, StringComparer.Ordinal))
            missing.Add("DURATION_SECONDS_REQUIRED");
        if (BenchmarkAsOf is null) missing.Add("BENCHMARK_DATE_REQUIRED");
        if (UncertaintyKind is null) missing.Add("UNCERTAINTY_KIND_REQUIRED");
        else if (UncertaintyKind == "RANGE_ONLY" && (low is null || high is null)) missing.Add("PRICE_RANGE_REQUIRED_FOR_RANGE_ONLY");
        if (CalibrationVersion is null) missing.Add("CALIBRATION_VERSION_REQUIRED");
        if (value is null && (low is null || high is null)) missing.Add("PRICE_REQUIRED");
        return missing;
    }

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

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

    /// <summary>Strict parse: exactly the canonical keys, each once; typed values; exact decimal strings (no binary floating
    /// point); ISO dates; the excerpt digest recomputed; the evidence quoted verbatim from the excerpt; and every stated price
    /// present in that evidence, so the price, currency and denominator cannot be altered under an unchanged excerpt.</summary>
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
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject())
            {
                if (!seen.Add(p.Name)) errors.Add("DUPLICATE_KEY:" + p.Name);
                if (!DocumentKeys.Contains(p.Name, StringComparer.Ordinal)) errors.Add("UNKNOWN_KEY:" + p.Name);
            }
            foreach (var k in DocumentKeys)
                if (!seen.Contains(k)) errors.Add("MISSING_KEY:" + k);
            if (errors.Count > 0) return (null, null, errors.Distinct().ToList());

            JsonElement Get(JsonElement o, string name) => o.GetProperty(name);
            string? Str(JsonElement o, string name, int max, bool required = false)
            {
                var v = Get(o, name);
                if (v.ValueKind == JsonValueKind.Null) { if (required) errors.Add(Code(name) + "_REQUIRED"); return null; }
                if (v.ValueKind != JsonValueKind.String) { errors.Add(Code(name) + "_NOT_STRING"); return null; }
                var t = v.GetString()!;
                if (t.Length == 0 || t.Length > max || t != t.Trim() || t.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')))
                { errors.Add(Code(name) + "_INVALID"); return null; }
                return t;
            }
            string? Choice(JsonElement o, string name, string[] allowed, bool required)
            {
                var t = Str(o, name, 64, required);
                if (t is not null && !allowed.Contains(t, StringComparer.Ordinal)) { errors.Add(Code(name) + "_INVALID"); return null; }
                return t;
            }
            int? Int(JsonElement o, string name, int min, int max, bool required = false)
            {
                var v = Get(o, name);
                if (v.ValueKind == JsonValueKind.Null) { if (required) errors.Add(Code(name) + "_REQUIRED"); return null; }
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max)
                { errors.Add(Code(name) + "_INVALID"); return null; }
                return n;
            }
            decimal? Dec(string name)
            {
                var t = Str(root, name, 32);
                if (t is null) return null;
                if (!ExactDecimal.IsMatch(t)) { errors.Add(Code(name) + "_NOT_EXACT_DECIMAL"); return null; }
                return decimal.Parse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            }
            BenchmarkDate? Period(string name)
            {
                var v = Get(root, name);
                if (v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.Object || v.EnumerateObject().Count() != 2
                    || !v.TryGetProperty("value", out _) || !v.TryGetProperty("precision", out _))
                { errors.Add(Code(name) + "_INVALID"); return null; }
                var stated = Str(v, "value", 10, true);
                var statedPrecision = Str(v, "precision", 8, true);
                var parsed = BenchmarkDate.TryCreate(stated, statedPrecision);
                if (parsed is null) errors.Add(Code(name) + "_INVALID");
                return parsed;
            }

            if (Str(root, "schema", 64) != Schema) errors.Add("SCHEMA_UNSUPPORTED");
            var metric = Str(root, "metric", 64, true);
            if (metric is not null && metric != metric.ToUpperInvariant()) errors.Add("METRIC_NOT_UPPERCASE");
            var url = Str(root, "sourceUrl", 2048, true);
            var publisher = Str(root, "publisher", 256, true);
            var publication = Period("publicationDate");
            var asOf = Period("benchmarkAsOf");
            DateOnly observed = default;
            var observedText = Str(root, "observedDate", 10, true);
            if (observedText is not null && !DateOnly.TryParseExact(observedText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out observed))
                errors.Add("OBSERVEDDATE_NOT_ISO_DATE");
            var capture = Str(root, "captureSha256", 64, true);
            if (capture is not null && !Sha256Hex.IsMatch(capture)) errors.Add("CAPTURESHA256_INVALID");
            // The durable capture receipt (e.g. a Factory research receipt id), when the capture came through one.
            var captureReference = Str(root, "captureReference", 160);
            var excerpt = Str(root, "excerpt", 16000, true);
            var excerptSha = Str(root, "excerptSha256", 64, true);
            if (excerpt is not null && excerptSha is not null && Sha256(excerpt) != excerptSha) errors.Add("EXCERPT_DIGEST_MISMATCH");
            var evidence = Str(root, "evidence", 4000, true);
            if (evidence is not null && excerpt is not null && !excerpt.Contains(evidence, StringComparison.Ordinal)) errors.Add("EVIDENCE_NOT_IN_EXCERPT");
            var country = Str(root, "countryCode", 2);
            if (country is not null && !Country.IsMatch(country)) errors.Add("COUNTRYCODE_INVALID");
            var sourceMarket = Str(root, "sourceMarket", 120);
            var channel = Choice(root, "mediaChannel", MediaChannels, true);
            var duration = Int(root, "durationSeconds", 1, 86400);
            BenchmarkDenominator? denominator = null;
            var d = Get(root, "denominator");
            if (d.ValueKind != JsonValueKind.Object || d.EnumerateObject().Count() != 3 || !d.TryGetProperty("unit", out _)
                || !d.TryGetProperty("count", out _) || !d.TryGetProperty("windowDays", out _))
                errors.Add("DENOMINATOR_INVALID");
            else
            {
                var unit = Choice(d, "unit", DenominatorUnits, true);
                var count = Int(d, "count", 1, 1_000_000_000, true);
                var window = Int(d, "windowDays", 1, 3660);
                if (unit is not null && count is not null) denominator = new(unit, count.Value, window);
            }
            var currency = Str(root, "currency", 3);
            if (currency is not null && !Bliss.Domain.Commercial.Iso4217.IsWellFormed(currency)) errors.Add("CURRENCY_INVALID");
            var basis = Choice(root, "currencyBasis", CurrencyBases, true);
            if (basis is not null && (currency is null) != (basis == "UNKNOWN")) errors.Add("CURRENCY_BASIS_INCONSISTENT");
            var value = Dec("value");
            var low = Dec("rangeLow");
            var high = Dec("rangeHigh");
            var sample = Int(root, "sampleSize", 1, int.MaxValue);
            var reliability = Choice(root, "reliability", Reliabilities, true);
            var uncertaintyKind = Choice(root, "uncertaintyKind", UncertaintyKinds, false);
            var uncertaintyValue = Dec("uncertaintyValue");
            if (uncertaintyValue is not null && !Statistics.Contains(uncertaintyKind ?? "", StringComparer.Ordinal))
                errors.Add("UNCERTAINTY_VALUE_WITHOUT_STATISTIC");
            if (uncertaintyValue is null && Statistics.Contains(uncertaintyKind ?? "", StringComparer.Ordinal))
                errors.Add("UNCERTAINTY_VALUE_REQUIRED");
            var uncertaintyNote = Str(root, "uncertaintyNote", 2000);
            var calibration = Str(root, "calibrationVersion", 64);
            var limitations = Str(root, "limitations", 4000);
            // The Supplier Research row's own provenance (e.g. the reconciled fixture row it came from), kept verbatim.
            var provenance = Get(root, "provenance");
            if (provenance.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)
                || Encoding.UTF8.GetByteCount(provenance.GetRawText()) > ProvenanceMaxBytes)
                errors.Add("PROVENANCE_INVALID");

            if (low is { } l && high is { } h && l > h) errors.Add("PRICE_RANGE_INVALID");
            if (value is not null && (low is not null || high is not null)) errors.Add("PRICE_VALUE_AND_RANGE");
            if ((low is null) != (high is null)) errors.Add("PRICE_RANGE_INCOMPLETE");
            if (value is null && low is null) errors.Add("PRICE_REQUIRED");
            // Dates: as-of and publication cannot follow the capture.
            foreach (var (when, label) in new[] { (publication, "PUBLICATIONDATE"), (asOf, "BENCHMARKASOF") })
                if (when is not null && observedText is not null && when.Earliest > observed) errors.Add(label + "_AFTER_OBSERVATION");
            // Binding: every stated price appears as a number in the quoted evidence.
            if (evidence is not null)
            {
                var numbers = EvidenceNumber.Matches(evidence).Select(m => m.Value.Replace(",", "", StringComparison.Ordinal))
                    .Select(t => decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : (decimal?)null)
                    .Where(n => n is not null).ToHashSet();
                foreach (var (price, label) in new[] { (value, "value"), (low, "rangeLow"), (high, "rangeHigh") })
                    if (price is not null && !numbers.Contains(price)) errors.Add("PRICE_NOT_IN_EVIDENCE:" + label);
            }
            if (errors.Count > 0) return (null, null, errors.Distinct().ToList());
            var profile = new BenchmarkEvidenceProfile(metric!, country, sourceMarket, channel!, duration, denominator!, currency, basis!,
                publication, asOf, observed, sample, reliability!, uncertaintyKind, uncertaintyValue, uncertaintyNote, calibration,
                capture!, captureReference, excerptSha!, evidence!, limitations);
            return (profile, new DocumentFacts(url!, publisher!, currency, value, low, high), []);
        }
    }

    private static string Code(string name) => name.ToUpperInvariant();
}

/// <summary>What `Count` units of the price buy: e.g. DOWNLOADS × 1000 within 30 days of release.</summary>
public sealed record BenchmarkDenominator(string Unit, int Count, int? WindowDays);

/// <summary>A source date at the precision the source actually states (DAY, MONTH or YEAR), never padded into false precision.</summary>
public sealed record BenchmarkDate(string Value, string Precision, DateOnly Earliest)
{
    public static BenchmarkDate? TryCreate(string? value, string? precision)
    {
        if (value is null || precision is null) return null;
        var format = precision switch { "DAY" => "yyyy-MM-dd", "MONTH" => "yyyy-MM", "YEAR" => "yyyy", _ => null };
        if (format is null || value.Length != format.Length
            || !DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return null;
        return new(value, precision, DateOnly.FromDateTime(parsed));
    }
}
