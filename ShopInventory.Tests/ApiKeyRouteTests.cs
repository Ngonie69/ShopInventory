using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Authentication;
using ShopInventory.Configuration;
using ShopInventory.Controllers;
using ShopInventory.Services;
using System.Reflection;

namespace ShopInventory.Tests;

/// <summary>
/// The transfer listener's key answers on the two routes the listener calls, and nowhere else. The other
/// keys are not limited by route.
/// </summary>
public sealed class ApiKeyRouteTests
{
    private const string Listener = "TransferEventListener";

    private static readonly SecuritySettings Shipped = new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(ApiFolder(), "appsettings.json"))
        .Build()
        .GetSection("Security")
        .Get<SecuritySettings>()!;

    [Theory]
    [InlineData("/api/DesktopIntegration/webhook/transfer-event", true)]
    [InlineData("/api/desktopintegration/webhook/transfer-event", true)]
    [InlineData("/api/DesktopIntegration/stock/monitored-warehouses", true)]
    [InlineData("/api/DesktopIntegration/stock/monitored-warehouses/", true)]
    [InlineData("/api/DesktopIntegration/webhook/transfer-event/other", false)]
    [InlineData("/api/DesktopIntegration/fiscal-transactions", false)]
    [InlineData("/api/Invoice", false)]
    [InlineData("/", false)]
    public async Task The_listener_key_is_held_to_its_routes(string path, bool accepted)
    {
        Assert.Equal(accepted, (await AuthenticateAsync(Listener, path)).Succeeded);
        Assert.Equal(accepted, (await AuthenticateAsync("transfereventlistener", path)).Succeeded);
    }

    [Fact]
    public async Task A_key_with_no_routes_listed_is_held_to_its_roles_alone()
    {
        Assert.True((await AuthenticateAsync("MainIntegration", "/api/Invoice")).Succeeded);
    }

    [Fact]
    public void The_listed_routes_exist()
    {
        var actual = typeof(DesktopIntegrationController).Assembly.GetTypes()
            .Where(type => type.Name.StartsWith("DesktopIntegration", StringComparison.Ordinal) &&
                           typeof(ControllerBase).IsAssignableFrom(type))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>())
            .Select(attribute => $"/api/DesktopIntegration/{attribute.Template}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var listed = Assert.Single(Shipped.ApiKeyRoutes);
        Assert.Equal(Listener, listed.Key);
        Assert.Equal(2, listed.Value.Count);
        Assert.All(listed.Value, route => Assert.Contains(route, actual));
    }

    [Fact]
    public void The_test_key_is_off_and_keeps_its_place()
    {
        // The rotation scripts and the deploy address the keys by position, so the entry stays.
        Assert.Equal(["MainIntegration", "TestIntegration", Listener], Shipped.ApiKeys.Select(key => key.Name));
        Assert.False(Shipped.ApiKeys[1].IsActive);
        Assert.Empty(Shipped.ApiKeys[1].Key);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(string keyName, string path)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<SecuritySettings>(settings => settings.ApiKeyRoutes = Shipped.ApiKeyRoutes);
        services.AddSingleton(StubProxy.For<IAuthService>((_, _) =>
            new ApiKeyConfig { Key = "k", Name = keyName, Roles = ["ApiUser"] }));
        services.AddAuthentication()
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(AuthenticationSchemes.ApiKey, _ => { });

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Path = path;
        context.Request.Headers["X-API-Key"] = "k";
        return await context.AuthenticateAsync(AuthenticationSchemes.ApiKey);
    }

    private static string ApiFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "ShopInventory.sln")))
        {
            folder = folder.Parent;
        }

        return Path.Combine(folder!.FullName, "ShopInventory");
    }
}
