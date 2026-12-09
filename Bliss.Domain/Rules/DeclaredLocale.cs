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
    public static string? PrimaryLanguage(string token)
    {
        var parts = token.Trim().Split('-', '_');
        var primary = parts[0].ToLowerInvariant();
        // Only well-shaped language tags participate in fallback matching. Preserve
        // literal-token matching separately for legacy names and declarations.
        if (primary.Length is < 2 or > 3 || !primary.All(c => c is >= 'a' and <= 'z')
            || parts.Skip(1).Any(p => p.Length is < 1 or > 8 || !p.All(c =>
                c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')))
            return null;
        return LanguageAliases.GetValueOrDefault(primary, primary);
    }
}
