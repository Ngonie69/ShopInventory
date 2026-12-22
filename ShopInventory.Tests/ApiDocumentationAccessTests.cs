using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Middleware;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>The API's documentation lists every route it has, and opens for administrators only.</summary>
public sealed class ApiDocumentationAccessTests
{
    [Theory]
    [InlineData("/swagger/index.html", null, StatusCodes.Status401Unauthorized)]
    [InlineData("/swagger/v1/swagger.json", null, StatusCodes.Status401Unauthorized)]
    [InlineData("/SWAGGER/v1/swagger.json", null, StatusCodes.Status401Unauthorized)]
    [InlineData("/swagger/v1/swagger.json", ApplicationRoles.Cashier, StatusCodes.Status403Forbidden)]
    [InlineData("/swagger/v1/swagger.json", ApplicationRoles.Admin, StatusCodes.Status200OK)]
    [InlineData("/api/health", null, StatusCodes.Status200OK)]
    public async Task The_documentation_is_for_administrators(string path, string? role, int expected)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(StubProxy.For<IAuthenticationService>((_, _) => Task.FromResult(role is null
                ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "Bearer")), "Bearer")))))
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseApiDocumentationAccess();
        app.Run(_ => Task.CompletedTask);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;

        await app.Build()(context);

        Assert.Equal(expected, context.Response.StatusCode);
    }
}
