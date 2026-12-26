namespace Bliss.Api.Operations;

// P0 production release (relay #575 8081514308): one place for the Factory origin that Bliss calls server-to-server.
// Every Factory client used to hard-code the staging host. The origin is now read once from Factory__BaseAddress
// (configuration key Factory:BaseAddress). When it is unset, the existing staging host is kept, so behaviour does not
// change until the owner deploys a production Factory and sets the variable. A malformed value fails closed: it is never
// silently replaced by the staging host. Only the origin is configurable; every route and credential check is unchanged.
public static class FactoryOrigin
{
    public const string StagingDefault = "https://alpha-hf-factory-engine-staging.up.railway.app/";
    private static readonly Lazy<Uri> Resolved = new(() => Resolve(Environment.GetEnvironmentVariable("Factory__BaseAddress")));

    public static Uri Base => Resolved.Value;
    public static bool UsesStagingDefault => Base.AbsoluteUri == StagingDefault;
    public static string Url(string relative) => new Uri(Base, relative).AbsoluteUri;

    public static Uri Resolve(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new Uri(StagingDefault);
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath != "/" || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.'))
            throw new InvalidOperationException("Factory__BaseAddress must be an https origin with no path, port, query or credentials.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }
}
