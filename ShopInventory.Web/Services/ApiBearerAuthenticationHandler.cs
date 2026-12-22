using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// Signs in a request for a file by the browser's session cookie, asking the API whose token it holds.
/// </summary>
public sealed class ApiBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IHttpClientFactory httpClientFactory,
    BrowserSessionStore sessions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiBearer";

    /// <summary>Where the request's own code finds the token to call the API with.</summary>
    public const string AccessTokenItem = "ApiBearer.AccessToken";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        try
        {
            if (BrowserSessionCookies.Read(Request, BrowserSessionKind.Staff) is not { } id
                || await sessions.ReadAsync(BrowserSessionKind.Staff, id) is not { AccessToken: var token })
            {
                return AuthenticateResult.NoResult();
            }

            var client = httpClientFactory.CreateClient("ShopInventoryApiUser");
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.SendAsync(request, Context.RequestAborted);
            if (!response.IsSuccessStatusCode)
            {
                return AuthenticateResult.Fail($"API bearer token rejected with status {(int)response.StatusCode}");
            }

            var user = await response.Content.ReadFromJsonAsync<UserInfo>(Context.RequestAborted);
            if (user == null || string.IsNullOrWhiteSpace(user.Username) || string.IsNullOrWhiteSpace(user.Role))
            {
                return AuthenticateResult.Fail("API bearer token did not resolve to a valid user");
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, user.Username),
                new(ClaimTypes.Role, user.Role)
            };

            claims.AddRange(CustomAuthStateProvider.AdditionalRoleClaims(user.Role, user.AdditionalRoles));

            if (!string.IsNullOrWhiteSpace(user.Email))
            {
                claims.Add(new Claim(ClaimTypes.Email, user.Email));
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            Context.Items[AccessTokenItem] = token;
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "API bearer token validation failed");
            return AuthenticateResult.Fail("API bearer token validation failed");
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

}
