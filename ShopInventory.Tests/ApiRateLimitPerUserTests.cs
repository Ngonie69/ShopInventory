using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShopInventory.Configuration;
using ShopInventory.Features.RateLimit;

namespace ShopInventory.Tests;

/// <summary>
/// The general API limit is each signed-in user's own, though the Web sends all of them on one key.
/// </summary>
/// <remarks>
/// On 2026-12-31 one page reading the audit log spent the one allowance every Web user shared, and other
/// people's requests, "who is signed in" among them, were answered 429. These go through the real
/// middleware and policies; the sign-in in front of them is a stand-in for the bearer scheme, which
/// leaves a user on the request only when the token validated.
/// </remarks>
public sealed class ApiRateLimitPerUserTests
{
    private const int Limit = 3;
    private const string WebKey = "the-web-portals-key";

    [Fact]
    public async Task One_Web_user_over_the_limit_does_not_stop_another()
    {
        await using var app = await StartAsync();
        using var http = Client(app);

        await SpendAsync(http, user: "chipo");

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(http, user: "chipo"));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(http, user: "tendai"));
    }

    [Fact]
    public async Task Users_do_not_spend_the_allowance_of_the_Webs_own_work()
    {
        await using var app = await StartAsync();
        using var http = Client(app);

        await SpendAsync(http, user: "chipo");

        Assert.Equal(HttpStatusCode.OK, await SendAsync(http, user: null));
    }

    [Fact]
    public async Task The_key_on_its_own_and_with_a_refused_token_share_the_keys_allowance()
    {
        // Or a different made-up token on each request would be a way round the limit.
        await using var app = await StartAsync();
        using var http = Client(app);

        await SpendAsync(http, user: null);

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(http, user: null));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(http, user: null, refusedToken: "made-up"));
    }

    [Fact]
    public async Task A_user_has_one_allowance_with_the_key_or_without_it()
    {
        await using var app = await StartAsync();
        using var http = Client(app);

        await SpendAsync(http, user: "chipo");

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(http, user: "chipo", key: null));
    }

    private static async Task SpendAsync(HttpClient http, string? user)
    {
        for (var request = 0; request < Limit; request++)
            Assert.Equal(HttpStatusCode.OK, await SendAsync(http, user));
    }

    private static async Task<HttpStatusCode> SendAsync(
        HttpClient http, string? user, string? key = WebKey, string? refusedToken = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/anything");
        if (key is not null)
            request.Headers.Add("X-API-Key", key);
        if (user is not null)
            request.Headers.Add("Authorization", $"Bearer valid-{user}");
        if (refusedToken is not null)
            request.Headers.Add("Authorization", $"Bearer {refusedToken}");

        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    private static HttpClient Client(WebApplication app) => new()
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First())
    };

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton<IRateLimitConfigStore>(new FixedRateLimitConfigStore(new RateLimitSettings
        {
            PermitLimit = Limit,
            WindowSeconds = 60,
            QueueLimit = 0
        }));
        builder.Services.AddProblemDetails();
        builder.Services.AddApiRateLimiting(new SecuritySettings
        {
            ApiKeys =
            [
                new ApiKeyConfig { Key = WebKey, Name = "MainIntegration", IsActive = true, ExpiresAt = DateTime.UtcNow.AddDays(1) }
            ]
        });

        var app = builder.Build();
        app.Use((context, next) =>
        {
            const string valid = "Bearer valid-";
            if (context.Request.Headers.Authorization.ToString() is { } header && header.StartsWith(valid, StringComparison.Ordinal))
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, header[valid.Length..])], "Bearer"));

            return next(context);
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.MapGet("/api/anything", () => Results.Ok()).RequireDefaultRateLimiting(ApiRateLimiting.ApiPolicy);
        await app.StartAsync();
        return app;
    }

    private sealed class FixedRateLimitConfigStore(RateLimitSettings settings) : IRateLimitConfigStore
    {
        public RateLimitSettings Current => settings;

        public Task UpdateAsync(RateLimitSettings newSettings, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ReloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
