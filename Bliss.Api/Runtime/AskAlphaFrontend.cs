namespace Bliss.Api.Runtime;

public static class AskAlphaFrontend
{
    public const string GatewayOrigin = "https://bkutbglzivfdnoerigyb.supabase.co";

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration["ALPHA_ASK_ALPHA_FRONTEND_ENABLED"] == "true";

    public static string Render(string html, bool enabled)
    {
        if (!enabled) return html;
        foreach (var required in new[] { "data-ask-alpha-ai=\"false\"",
            "id=\"ask-alpha-ai-consent-panel\" hidden", "id=\"ask-alpha-ai-consent\" type=\"checkbox\"",
            "This is a scripted guide, not a live AI model.",
            "Guided answers only · No live AI · Messages stay in this tab and are not submitted." })
            if (!html.Contains(required, StringComparison.Ordinal))
                throw new InvalidOperationException("Ask Alpha AI consent/release controls missing.");

        return html.Replace("data-ask-alpha-ai=\"false\"", "data-ask-alpha-ai=\"true\"", StringComparison.Ordinal)
            .Replace("This is a scripted guide, not a live AI model.",
                "Optional AI answers require your explicit processing consent. AI may be inaccurate and is not human support or a binding quote.", StringComparison.Ordinal)
            .Replace("Guided answers only · No live AI · Messages stay in this tab and are not submitted.",
                "Up to 12 questions per session. Guided help stays local; consented AI sends your message and up to four recent AI chat turns to OpenAI. ALPHA records limited consent and usage receipts.", StringComparison.Ordinal);
    }

    public static async Task ServeAsync(HttpContext context, string frontendRoot, bool enabled)
    {
        var html = Render(await File.ReadAllTextAsync(Path.Combine(frontendRoot, "index.html"), context.RequestAborted), enabled);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.WriteAsync(html, context.RequestAborted);
    }
}
