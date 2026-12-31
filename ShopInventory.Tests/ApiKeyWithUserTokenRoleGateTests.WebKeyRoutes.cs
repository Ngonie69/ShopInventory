using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShopInventory.Authentication;
using ShopInventory.Configuration;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>
/// The routes the Web's key is held to (<c>Security:ApiKeyRoutes</c>) answer it with the one role it ships
/// with, and so do the scheduled emails and the customer portal behind them.
/// </summary>
public sealed partial class ApiKeyWithUserTokenRoleGateTests
{
    [Fact]
    public async Task The_Web_key_alone_passes_every_route_it_is_held_to()
    {
        var roles = ApiKeyRouteTests.WebKeyShippedRoles;
        Assert.Equal([ApplicationRoles.ApiUser], roles);
        await using var services = BuildServices(roles);
        var actions = ApiKeyRouteTests.ActionsByRoute();

        var refused = new List<string>();
        foreach (var route in ApiKeyRouteTests.WebKeyRoutes)
        {
            var outcome = await EvaluateAsync(services, actions[route], WebApiKey, bearerToken: null);
            if (!outcome.Result.Succeeded)
            {
                refused.Add(route);
            }
        }

        Assert.Empty(refused);
    }

    /// <summary>%0A in a path arrives decoded, and a token's header is whatever its sender wrote.</summary>
    [Fact]
    public async Task A_caller_cannot_write_a_log_line_of_its_own()
    {
        await using var services = BuildServices();
        services.GetRequiredService<IOptions<SecuritySettings>>().Value.ApiKeyRoutes["ShopInventory.Web"] = ["GET /api/Product"];
        var log = new CapturingLogger();
        services.GetRequiredService<ILoggerFactory>().AddProvider(new OneLog(log));

        var key = Request(services);
        key.Request.Path = "/api/invoice\n[00:00:00 INF] forged";
        key.Request.Headers["X-API-Key"] = WebApiKey;
        await key.AuthenticateAsync(AuthenticationSchemes.ApiKey);

        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = $$"""{"iss":"{{Jwt.Issuer}}","aud":"{{Jwt.Audience}}","exp":4102444800}""";
        var token = Request(services);
        token.Request.Headers.Authorization =
            $"Bearer {Part("""{"alg":"HS256","typ":"JWT","kid":"x\n[00:00:00 INF] forged"}""")}.{Part(payload)}.{Part("no signature")}";
        await token.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);

        var warnings = log.AtOrAbove(LogLevel.Warning).Select(entry => entry.Message).ToList();
        Assert.Contains(warnings, message => message.Contains("not one of its routes"));
        Assert.Contains(warnings, message => message.StartsWith("JWT authentication failed"));
        Assert.All(log.Entries.Where(entry => entry.Message.Contains("forged")), entry => Assert.DoesNotContain('\n', entry.Message));
    }

    /// <summary>
    /// The Web's key beside a signed-in user's token, on a route the key is not held to, is every page the
    /// Web shows. It wrote 2,412 lines in three and a half hours of 2026-12-31. The same key on its own is
    /// still a warning and a failure.
    /// </summary>
    [Fact]
    public async Task The_Web_key_beside_a_signed_in_user_writes_nothing_and_alone_is_a_warning()
    {
        await using var services = BuildServices();
        services.GetRequiredService<IOptions<SecuritySettings>>().Value.ApiKeyRoutes["ShopInventory.Web"] = ["GET /api/Product"];
        var log = new CapturingLogger();
        services.GetRequiredService<ILoggerFactory>().AddProvider(new OneLog(log));

        var beside = Request(services);
        beside.Request.Path = "/api/useractivity";
        beside.Request.Headers["X-API-Key"] = WebApiKey;
        beside.Request.Headers.Authorization = $"Bearer {UserToken(ApplicationRoles.Cashier)}";
        var besideResult = await beside.AuthenticateAsync(AuthenticationSchemes.ApiKey);

        Assert.True(besideResult.None);
        Assert.Empty(log.AtOrAbove(LogLevel.Information));

        var alone = Request(services);
        alone.Request.Path = "/api/useractivity";
        alone.Request.Headers["X-API-Key"] = WebApiKey;
        var aloneResult = await alone.AuthenticateAsync(AuthenticationSchemes.ApiKey);

        Assert.NotNull(aloneResult.Failure);
        Assert.Contains(log.AtOrAbove(LogLevel.Warning), entry => entry.Message.Contains("not one of its routes"));
    }

    private static DefaultHttpContext Request(IServiceProvider services) =>
        new() { RequestServices = services.CreateScope().ServiceProvider, Request = { Method = "GET" } };

    private sealed class OneLog(ILogger log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => categoryName.StartsWith("ShopInventory") ? log : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() { }
    }
}
