namespace Bliss.Domain.Rules;

// AGM-015 T08: one reading of a declared (never verified) country or language, shared by the deterministic match rule
// and the creator market map, so a creator counted as supply for a market is evaluated against that market's demand
// under the same declaration instead of being silently discarded as ineligible.
public static class DeclaredLocale
{
    // Registration rule: trimmed, upper-cased, exactly two ASCII A-Z letters. Null when absent or malformed (unknown).
    public static string? CanonicalCountry(string? declared)
    {
        var t = declared?.Trim().ToUpperInvariant();
        return t is { Length: 2 } && t.All(c => c is >= 'A' and <= 'Z') ? t : null;
    }

    // ISO 639-2/3 (and the deprecated "in") forms of two-letter codes in use; they name the same language.
    public static readonly IReadOnlyDictionary<string, string> LanguageAliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["eng"] = "en", ["spa"] = "es", ["msa"] = "ms", ["may"] = "ms", ["zsm"] = "ms", ["ind"] = "id", ["in"] = "id",
        ["ron"] = "ro", ["rum"] = "ro", ["tgl"] = "tl"
    };

    // Primary language of one declared token: subtag before '-' or '_', lower-case, alias-folded ("en-PH", "eng" -> "en").
    public static string PrimaryLanguage(string token)
    {
        var primary = token.Trim().Split('-', '_')[0].ToLowerInvariant();
        return LanguageAliases.GetValueOrDefault(primary, primary);
    }
}
