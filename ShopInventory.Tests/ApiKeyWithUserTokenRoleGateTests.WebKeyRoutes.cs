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
}
