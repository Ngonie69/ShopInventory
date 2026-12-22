using Microsoft.AspNetCore.Authentication;
using ShopInventory.Authentication;
using ShopInventory.Models;

namespace ShopInventory.Middleware;

/// <summary>
/// Shows the API documentation to administrators only. It lists every route, its inputs and its roles,
/// and was readable by anyone.
/// </summary>
/// <remarks>
/// The portal's API Documentation page sends the signed-in administrator's token along. It runs before
/// <c>UseSwagger</c>, which answers without reaching the authentication middleware, so it authenticates
/// the request itself.
/// </remarks>
public static class ApiDocumentationAccess
{
    public static IApplicationBuilder UseApiDocumentationAccess(this IApplicationBuilder app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments("/swagger"), docs => docs.Use(async (context, next) =>
        {
            var caller = await context.AuthenticateAsync(AuthenticationSchemes.Jwt);
            if (!caller.Succeeded)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            }
            else if (!caller.Principal.IsInRole(ApplicationRoles.Admin))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            }
            else
            {
                context.Response.Headers.CacheControl = "no-store";
                await next(context);
            }
        }));
}
