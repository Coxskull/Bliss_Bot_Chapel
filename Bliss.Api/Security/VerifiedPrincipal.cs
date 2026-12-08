using System.Security.Claims;
using System.Text.Json;

namespace Bliss.Api.Security;

// T02: explicit, server-derived provenance of WHO performed an action, kept separate from the ActorLabel (which stays a
// display label or, on staff routes, the raw subject, with its existing semantics). A principal is VERIFIED only when
// authentication is enabled, the request is authenticated, exactly one "sub" claim exists, that claim was issued by the
// configured authority (Claim.Issuer is set by the token handler from the validated token, never from request input),
// and the subject is a non-nil UUID. Syntax of a label is never evidence: a UUID-shaped display name is not a subject.
public sealed record VerifiedPrincipal(string Issuer, string Subject)
{
    public const string Schema = "alpha.verified-principal/v1";
    // Append-only WeddingPlannerAuditEvent action that binds a principal to one exact row, written in the row's transaction.
    public const string AuditAction = "VERIFIED_PRINCIPAL_BOUND";
    public const string AcademyCandidate = "ACADEMY_CANDIDATE", AcademyReview = "ACADEMY_REVIEW", AiRunRequest = "AI_RUN_REQUEST";
    // Who imported held Factory artwork into Academy. Never the producer of that artwork.
    public const string AcademyImporter = "ACADEMY_IMPORTER";

    public static VerifiedPrincipal? From(BlissAuthenticationOptions auth, ClaimsPrincipal user)
    {
        if (!auth.Enabled || user.Identity?.IsAuthenticated != true) return null;
        var issuer = auth.Authority.Trim().TrimEnd('/');
        if (issuer.Length is 0 or > 512) return null;
        var subjects = user.FindAll("sub").ToArray();
        if (subjects.Length != 1) return null;
        var claim = subjects[0];
        if (!string.Equals(claim.Issuer.Trim().TrimEnd('/'), issuer, StringComparison.Ordinal)) return null;
        return Guid.TryParseExact(claim.Value.Trim(), "D", out var subject) && subject != Guid.Empty
            ? new VerifiedPrincipal(issuer, subject.ToString("D")) : null;
    }

    private sealed record Binding(string Schema, string Kind, Guid RowId, string Issuer, string Subject);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Detail(string kind, Guid rowId) => JsonSerializer.Serialize(new Binding(Schema, kind, rowId, Issuer, Subject), Json);

    // Parses one audit Detail written by Detail(). Anything else (legacy rows, other schemas, malformed) is not evidence.
    public static (string Kind, Guid RowId, VerifiedPrincipal Principal)? Parse(string? detail)
    {
        if (string.IsNullOrEmpty(detail) || detail.Length > 2000) return null;
        try
        {
            var b = JsonSerializer.Deserialize<Binding>(detail, Json);
            if (b is null || b.Schema != Schema || b.RowId == Guid.Empty || string.IsNullOrEmpty(b.Kind) || string.IsNullOrEmpty(b.Issuer)
                || !Guid.TryParseExact(b.Subject, "D", out var s) || s == Guid.Empty) return null;
            return (b.Kind, b.RowId, new VerifiedPrincipal(b.Issuer, s.ToString("D")));
        }
        catch (JsonException) { return null; }
    }
}
