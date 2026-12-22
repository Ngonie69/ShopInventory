namespace ShopInventory.Web.Middleware;

/// <summary>
/// Lets browsers keep the font files under wwwroot/lib for good, instead of asking about each one on every page.
/// </summary>
/// <remarks>
/// The stylesheets name the fonts themselves, so @Assets cannot put a fingerprint in their addresses, and
/// MapStaticAssets answers any address without one as <c>no-cache</c>. Each address carries the font's version
/// instead (see wwwroot/lib/fonts/README.md), so a changed font has to come with a changed address.
/// </remarks>
public sealed class FontCacheMiddleware(RequestDelegate next)
{
    public const string CacheControl = "public, max-age=31536000, immutable";

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/lib")
            && context.Request.Path.Value!.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified)
                {
                    context.Response.Headers.CacheControl = CacheControl;
                }

                return Task.CompletedTask;
            });
        }

        return next(context);
    }
}
