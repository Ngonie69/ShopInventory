using System.Security.Claims;

namespace ShopInventory.Web.Services;

/// <summary>The cookies that name a browser's sessions, and the two requests that set and clear them.</summary>
public static class BrowserSessionCookies
{
    public const string OpenPath = "/session/open";
    public const string ClosePath = "/session/close";

    private const string ClaimPrefix = "browser-session:";

    public static string NameOf(BrowserSessionKind kind) =>
        kind == BrowserSessionKind.Staff ? "sis-staff" : "sis-customer";

    /// <summary>
    /// The session a request names, unless the request was sent by a page of another site. SameSite keeps
    /// the cookie off most of those, but not off a sibling host's, whose script could otherwise open a
    /// connection here as the person signed in.
    /// </summary>
    public static string? Read(HttpRequest request, BrowserSessionKind kind) =>
        IsFromThisSite(request) && request.Cookies.TryGetValue(NameOf(kind), out var id) && !string.IsNullOrWhiteSpace(id)
            ? id
            : null;

    /// <summary>What a connection's page is told of its cookies: it cannot read them for itself.</summary>
    /// <remarks>
    /// Not an authenticated identity: antiforgery ties its tokens to the claims of those, and these change
    /// with every sign-in.
    /// </remarks>
    public static ClaimsIdentity Describe(HttpRequest request) =>
        new(Enum.GetValues<BrowserSessionKind>()
            .Select(kind => (kind, Id: Read(request, kind)))
            .Where(session => session.Id is not null)
            .Select(session => new Claim(ClaimPrefix + session.kind, session.Id!)));

    public static string? IdFrom(ClaimsPrincipal connection, BrowserSessionKind kind) =>
        connection.FindFirst(ClaimPrefix + kind)?.Value;

    public static void MapBrowserSessionCookies(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(OpenPath, async (OpenRequest body, HttpContext context, BrowserSessionStore sessions) =>
        {
            if (!IsFromThisSite(context.Request) || await sessions.RedeemAsync(body.Ticket) is not { } session)
            {
                return Results.BadRequest();
            }

            context.Response.Cookies.Append(NameOf(session.Kind), session.Id, Options(context.Request));
            return Results.NoContent();
        }).AllowAnonymous();

        endpoints.MapPost(ClosePath, (CloseRequest body, HttpContext context) =>
        {
            if (!IsFromThisSite(context.Request))
            {
                return Results.BadRequest();
            }

            context.Response.Cookies.Delete(NameOf(body.Kind), Options(context.Request));
            return Results.NoContent();
        }).AllowAnonymous();
    }

    /// <summary>
    /// A browser names the page's origin on every connection and every post. It has to be the host asked
    /// for, or the public name, which is what the browser saw where a proxy asked for another.
    /// </summary>
    private static bool IsFromThisSite(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var site))
        {
            return false;
        }

        var publicHosts = request.HttpContext.RequestServices.GetRequiredService<IConfiguration>()
            .GetSection("ReverseProxy:ForwardedHosts").Get<string[]>() ?? [];
        return string.Equals(site.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase)
            || publicHosts.Contains(site.Authority, StringComparer.OrdinalIgnoreCase);
    }

    private static CookieOptions Options(HttpRequest request) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = request.IsHttps || request.Headers.Origin.ToString().StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        Path = "/",
        // The longest a browser allows. How long the session lasts is decided here, not by the cookie.
        MaxAge = TimeSpan.FromDays(400),
        IsEssential = true
    };

    private sealed record OpenRequest(string Ticket);

    private sealed record CloseRequest(BrowserSessionKind Kind);
}
