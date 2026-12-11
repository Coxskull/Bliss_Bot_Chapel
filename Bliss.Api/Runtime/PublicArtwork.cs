namespace Bliss.Api.Runtime;

// Reviewed, original homepage artwork. Exact file names only: a shared folder prefix must never
// publish other files that may later be placed beside these assets.
public static class PublicArtwork
{
    public static readonly IReadOnlyList<string> Names = new[]
    {
        "globe-560", "globe-1120",
        "chapel-480", "chapel-800", "askalpha-480", "askalpha-800", "academy-480", "academy-800",
        "matchmaking-480", "matchmaking-800", "fleet-480", "fleet-800", "realestate-480", "realestate-800"
    };

    public static readonly IReadOnlySet<string> Paths = new HashSet<string>(
        Names.SelectMany(name => new[] { $"/assets/agx/{name}.webp", $"/assets/agx/{name}.avif" }),
        StringComparer.OrdinalIgnoreCase);
}
