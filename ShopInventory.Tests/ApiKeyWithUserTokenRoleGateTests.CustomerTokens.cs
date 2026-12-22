using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Authentication;
using ShopInventory.Controllers;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>A staff token and a van sales customer's are signed apart, so neither is read as the other.</summary>
public sealed partial class ApiKeyWithUserTokenRoleGateTests
{
    [Fact]
    public async Task Neither_kind_of_token_is_accepted_as_the_other()
    {
        await using var services = BuildServices();
        var customerPolicy = await NamedPolicyAsync(services, "VanSalesCustomerAccess");
        var staffPolicy = await NamedPolicyAsync(services, "ApiAccess");

        Assert.True((await EvaluateAsync(services, customerPolicy, null, VanSalesCustomerToken())).Result.Succeeded);
        Assert.True((await EvaluateAsync(services, staffPolicy, null, UserToken(ApplicationRoles.Admin))).Result.Succeeded);

        // Challenged, not forbidden: the token itself is refused before any role is looked at.
        Assert.True((await EvaluateAsync(services, staffPolicy, null, VanSalesCustomerToken())).Result.Challenged);
        Assert.True((await EvaluateAsync(services, customerPolicy, null, UserToken(ApplicationRoles.Admin))).Result.Challenged);
        Assert.True((await EvaluateAsync(services, customerPolicy, null, OldVanSalesCustomerToken())).Result.Challenged);
    }

    /// <summary>The rate limiter reads the user UseAuthentication found, so it has to find the customer.</summary>
    [Theory]
    [InlineData("/api/van-sales-customer/orders", true)]
    [InlineData("/api/van-sales-customer-accounts", false)]
    [InlineData("/api/invoice", false)]
    public async Task The_customer_is_on_the_request_under_the_customer_routes_only(string path, bool customer)
    {
        await using var services = BuildServices();

        Assert.Equal(customer, (await DefaultAuthenticateAsync(services, path, VanSalesCustomerToken())).Succeeded);
        Assert.Equal(!customer, (await DefaultAuthenticateAsync(services, path, UserToken(ApplicationRoles.Cashier))).Succeeded);
    }

    [Fact]
    public void Every_customer_endpoint_is_under_the_path_customer_tokens_are_read_on()
    {
        var customerActions = typeof(InvoiceController).Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(action => action.GetCustomAttributes<AuthorizeAttribute>()
                .Concat(action.DeclaringType!.GetCustomAttributes<AuthorizeAttribute>())
                .Any(gate => gate.Policy == "VanSalesCustomerAccess"))
            .ToList();

        Assert.NotEmpty(customerActions);
        Assert.All(customerActions, action =>
        {
            var route = action.DeclaringType!.GetCustomAttribute<RouteAttribute>()!.Template;
            Assert.True(new PathString("/" + route).StartsWithSegments(ApiJwtBearer.CustomerPath), route);
        });
    }

    private static async Task<AuthenticateResult> DefaultAuthenticateAsync(ServiceProvider services, string path, string token)
    {
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Path = path;
        context.Request.Headers.Authorization = $"Bearer {token}";
        return await context.AuthenticateAsync();
    }
}
