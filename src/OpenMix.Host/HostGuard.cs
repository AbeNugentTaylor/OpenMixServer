using System.Security.Cryptography;

/// <summary>Protects the actions only the OpenMix window may take (settings, saved mixes, collection, card content,
/// mode changes, setup): each request must carry this run's secret token in the <c>X-OpenMix-Token</c> header, come
/// from this PC, and not come from another web site. The window gets the token in its URL fragment; phones never see
/// it, and a custom header can't be sent by another site's page without a CORS preflight, which OpenMix never allows.
/// Phone gameplay routes stay open to the local network.</summary>
static class HostGuard
{
    public static readonly string Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    /// <summary>Routes phones use during play; everything else that changes state needs the token.</summary>
    static readonly string[] PhoneRoutes =
        { "/api/join", "/api/play", "/api/draw", "/api/clear", "/api/undo", "/api/team", "/api/action", "/api/button", "/api/leave" };

    public static string WindowUrl(string url) => url + "#t=" + Token;

    /// <summary><c>--ipad</c>: the iPad page reaches OpenMix through Tailscale Serve, which forwards from this PC
    /// (so requests arrive from loopback) with the page's https://*.ts.net origin. When on, that origin counts as
    /// this PC's own, and the page may fetch the token from <c>/api/host-token</c> (loopback, same-origin only).</summary>
    public static bool RemoteHost { get; set; }

    static bool OriginOk(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        if (o.IsLoopback) return true;
        return RemoteHost && o.Scheme == Uri.UriSchemeHttps && o.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The Host header names this PC (not a rebound DNS name pointing at it).</summary>
    static bool HostOk(HttpRequest req)
    {
        string h = req.Host.Host;
        return h is "localhost" or "127.0.0.1" or "::1" or "[::1]"
            || (RemoteHost && h.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Hands this run's token to the iPad page (see <see cref="RemoteHost"/>).</summary>
    public static void MapTokenEndpoint(WebApplication app) => app.MapGet("/api/host-token", (HttpContext ctx) =>
    {
        if (ctx.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip)) return Results.StatusCode(403);
        if (!HostOk(ctx.Request) || !OriginOk(ctx)) return Results.StatusCode(403);
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site != "same-origin" && site != "none") return Results.StatusCode(403);
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { token = Token });
    });

    public static void Use(WebApplication app, bool allowPhoneRoutes)
    {
        app.Use(async (ctx, next) =>
        {
            var req = ctx.Request;
            bool changes = !HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && !HttpMethods.IsOptions(req.Method);
            if (changes && req.Path.StartsWithSegments("/api"))
            {
                bool phone = allowPhoneRoutes && PhoneRoutes.Any(p => req.Path.StartsWithSegments(p));
                if (!phone && !Allowed(ctx)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            }
            await next();
        });
    }

    static bool Allowed(HttpContext ctx)
    {
        if (ctx.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip)) return false;
        if (!OriginOk(ctx)) return false;
        var given = ctx.Request.Headers["X-OpenMix-Token"].ToString();
        return given.Length == Token.Length && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(given), System.Text.Encoding.ASCII.GetBytes(Token));
    }
}
