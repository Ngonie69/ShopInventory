using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace ShopInventory.Web.Services;

/// <summary>
/// A pass-through authentication handler for Blazor Server apps.
/// Actual authentication is handled by CustomAuthStateProvider from the browser's session.
/// This handler returns an anonymous authenticated principal to allow the HTTP request through,
/// then Blazor's AuthorizeRouteView handles real authorization after WebSocket connection.
/// </summary>
public class BlazorServerAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public BlazorServerAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Path.StartsWithSegments("/download"))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        // Return a successful authenticated principal to let the request through.
        // Blazor's AuthorizeRouteView will handle real authorization once the circuit is open.
        // The authentication type must be set for IsAuthenticated to return true.
        // A Name claim is REQUIRED because the antiforgery system needs a unique Name
        // on all authenticated identities to generate tokens during SSR.
        // Without this, page reloads fail with a blank page because the antiforgery token
        // cannot be generated, preventing Blazor from establishing the SignalR circuit.
        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, "blazor-server-user") },
            "BlazorServer");
        var principal = new ClaimsPrincipal(identity);

        // A circuit cannot read cookies, so the connection it is opened on says which sessions they name.
        if (Request.Path.StartsWithSegments("/_blazor"))
        {
            principal.AddIdentity(BrowserSessionCookies.Describe(Request));
        }

        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // Don't redirect - Blazor's AuthorizeRouteView will show the login page
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        // Don't redirect - let Blazor handle it
        return Task.CompletedTask;
    }
}
