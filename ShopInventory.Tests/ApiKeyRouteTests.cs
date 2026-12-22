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
/// Each service key answers on the routes its caller uses, and nowhere else: the transfer listener's on
/// two, the Web's on the reads it makes with no user signed in (its scheduled emails, its cache of master
/// data and the customer portal).
/// </summary>
public sealed class ApiKeyRouteTests
{
    private const string Listener = "TransferEventListener";
    private const string Web = "MainIntegration";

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
        Assert.True((await AuthenticateAsync("SomeOtherIntegration", "/api/Invoice")).Succeeded);
    }

    /// <summary>What ShopInventory.Web asks for with its key alone, as it writes the addresses.</summary>
    [Theory]
    [InlineData("/api/statement/SPA059")]
    [InlineData("/api/statement/generate/SPA059")]
    [InlineData("/api/incomingpayment/customer/SPA059")]
    [InlineData("/api/businesspartner")]
    [InlineData("/api/businesspartner/SPA059")]
    [InlineData("/api/businesspartner/paymentterms/-1")]
    [InlineData("/api/salesorder")]
    [InlineData("/api/creditnote")]
    [InlineData("/api/creditnote/customers")]
    [InlineData("/api/invoice/48366")]
    [InlineData("/api/invoice/48366/pdf")]
    [InlineData("/api/invoice/48366/attachments")]
    [InlineData("/api/invoice/48366/attachments/12/download")]
    [InlineData("/api/invoice/customer/SPA059")]
    [InlineData("/api/invoice/open")]
    [InlineData("/api/invoice/pods")]
    [InlineData("/api/invoice/pod-upload-status")]
    [InlineData("/api/product")]
    [InlineData("/api/product/groups")]
    [InlineData("/api/price/cached")]
    [InlineData("/api/stock/warehouses")]
    [InlineData("/api/report-product-groups")]
    [InlineData("/api/van-sales/truck-report")]
    [InlineData("/api/van-sales/management-extras")]
    [InlineData("/api/RateLimit/check")]
    public async Task The_Web_key_reads_what_the_Web_reads_on_its_own(string path)
    {
        Assert.True((await AuthenticateAsync(Web, path)).Succeeded);
        Assert.False((await AuthenticateAsync(Web, path, "POST")).Succeeded);
        Assert.False((await AuthenticateAsync(Web, path, "DELETE")).Succeeded);
    }

    [Theory]
    [InlineData("GET", "/api/UserManagement")]
    [InlineData("GET", "/api/User")]
    [InlineData("GET", "/api/Backup")]
    [InlineData("GET", "/api/RateLimit")]
    [InlineData("GET", "/api/invoice")]
    [InlineData("GET", "/api/invoice/paged")]
    [InlineData("GET", "/api/invoice/48366/attachments/x/download")]
    [InlineData("GET", "/api/businesspartner/a/b")]
    [InlineData("GET", "/api/DesktopIntegration/sales")]
    [InlineData("POST", "/api/invoice")]
    [InlineData("POST", "/api/DesktopIntegration/webhook/transfer-event")]
    public async Task The_Web_key_opens_nothing_else(string method, string path)
    {
        Assert.False((await AuthenticateAsync(Web, path, method)).Succeeded);
    }

    [Fact]
    public void The_listed_routes_exist()
    {
        var actual = ActionsByRoute();

        Assert.Equal([Web, Listener], Shipped.ApiKeyRoutes.Keys.Order());
        Assert.Equal(2, Shipped.ApiKeyRoutes[Listener].Count);
        Assert.All(Shipped.ApiKeyRoutes[Listener], route => Assert.Contains(actual.Keys, key => key.EndsWith($" {route}", StringComparison.OrdinalIgnoreCase)));
        Assert.All(Shipped.ApiKeyRoutes[Web], route =>
        {
            Assert.StartsWith("GET /api/", route);
            Assert.Contains(route, actual.Keys);
        });
    }

    [Fact]
    public void No_shipped_key_holds_Admin()
    {
        Assert.All(Shipped.ApiKeys, key => Assert.DoesNotContain("Admin", key.Roles));
    }

    /// <summary>Every action by "METHOD /route", the way <see cref="SecuritySettings.ApiKeyRoutes"/> writes one.</summary>
    internal static Dictionary<string, MethodInfo> ActionsByRoute()
    {
        var actions = new Dictionary<string, MethodInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var controller in typeof(DesktopIntegrationController).Assembly.GetTypes()
                     .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            var prefixes = controller.GetCustomAttributes<RouteAttribute>()
                .Select(route => route.Template.Replace("[controller]", controller.Name[..^"Controller".Length], StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var attribute in method.GetCustomAttributes<HttpMethodAttribute>())
                {
                    foreach (var prefix in prefixes)
                    {
                        var path = $"/{prefix}/{attribute.Template}".TrimEnd('/');
                        foreach (var verb in attribute.HttpMethods)
                        {
                            actions.TryAdd($"{verb} {path}", method);
                        }
                    }
                }
            }
        }

        return actions;
    }

    internal static IReadOnlyList<string> WebKeyRoutes => Shipped.ApiKeyRoutes[Web];

    internal static IReadOnlyList<string> WebKeyShippedRoles => Shipped.ApiKeys[0].Roles;

    [Fact]
    public void The_test_key_is_off_and_keeps_its_place()
    {
        // The rotation scripts and the deploy address the keys by position, so the entry stays.
        Assert.Equal(["MainIntegration", "TestIntegration", Listener], Shipped.ApiKeys.Select(key => key.Name));
        Assert.False(Shipped.ApiKeys[1].IsActive);
        Assert.Empty(Shipped.ApiKeys[1].Key);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(string keyName, string path, string method = "GET")
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<SecuritySettings>(settings => settings.ApiKeyRoutes = Shipped.ApiKeyRoutes);
        services.AddSingleton(StubProxy.For<IAuthService>((_, _) =>
            new ApiKeyConfig { Key = "k", Name = keyName, Roles = ["ApiUser"] }));
        services.AddAuthentication()
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(AuthenticationSchemes.ApiKey, _ => { });

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Method = method;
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
