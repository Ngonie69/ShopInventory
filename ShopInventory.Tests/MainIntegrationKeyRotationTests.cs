using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Health;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// scripts/Rotate-MainIntegrationApiKey.ps1 rotates the Web's key by moving the old key from index 0
/// to a spare Security:ApiKeys index, with web.config variables only, and putting the new key at index
/// 0, which keeps its name and roles from appsettings.json (the deploy stamps that index's ExpiresAt).
/// These tests bind the shipped appsettings.json with those variables over it, as the API does in
/// production, and hold the API to what the rotation relies on. See
/// docs/operations/mainintegration-api-key-rotation.md.
/// </summary>
public sealed class MainIntegrationKeyRotationTests
{
    private const string OldKey = "old-main-integration-key-000000000000000000000000000000000000";
    private const string NewKey = "new-main-integration-key-111111111111111111111111111111111111";
    private const string ListenerKey = "transfer-listener-key-2222222222222222222222222222222222222222";

    private static readonly string NewExpiry = Iso(DateTime.UtcNow.Date.AddDays(90).AddSeconds(-1));
    private static readonly string OldExpiry = Iso(DateTime.UtcNow.AddDays(10));

    private static string Iso(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    // What each step leaves in the API's web.config, as configuration keys (__ in a variable name is :).
    private static Dictionary<string, string?> BeforeRotation() => new()
    {
        ["Security:ApiKeys:0:Key"] = OldKey,
        ["Security:ApiKeys:0:ExpiresAt"] = OldExpiry,
        ["Security:ApiKeys:2:Key"] = ListenerKey,
        ["Security:ApiKeys:2:ExpiresAt"] = Iso(DateTime.UtcNow.AddDays(60))
    };

    private static Dictionary<string, string?> AfterAddKey()
    {
        var variables = BeforeRotation();
        variables["Security:ApiKeys:0:Key"] = NewKey;
        variables["Security:ApiKeys:0:ExpiresAt"] = NewExpiry;
        variables["Security:ApiKeys:3:Name"] = "MainIntegration";
        variables["Security:ApiKeys:3:Key"] = OldKey;
        variables["Security:ApiKeys:3:Roles:0"] = "Admin";
        variables["Security:ApiKeys:3:Roles:1"] = "ApiUser";
        variables["Security:ApiKeys:3:IsActive"] = "true";
        variables["Security:ApiKeys:3:ExpiresAt"] = OldExpiry;
        return variables;
    }

    private static Dictionary<string, string?> AfterRetireOldKey()
    {
        var variables = AfterAddKey();
        foreach (var name in variables.Keys.Where(name => name.StartsWith("Security:ApiKeys:3:", StringComparison.Ordinal)).ToList())
        {
            variables.Remove(name);
        }

        return variables;
    }

    // The shipped appsettings.json, with the web.config variables over it.
    private static SecuritySettings Bind(Dictionary<string, string?> webConfigVariables) =>
        new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddInMemoryCollection(webConfigVariables)
            .Build()
            .GetSection("Security")
            .Get<SecuritySettings>()!;

    // ValidateApiKey reads only the key table built in the constructor, so nothing else is needed.
    private static AuthService AuthServiceFor(SecuritySettings settings) => new(
        null!,
        Options.Create(new JwtSettings()),
        Options.Create(settings),
        new CapturingLogger<AuthService>(),
        StubProxy.Unused<ITwoFactorPendingStore>(),
        StubProxy.Unused<ITwoFactorService>(),
        null!);

    [Fact]
    public void The_deploy_stamps_index_0_and_index_0_is_MainIntegration()
    {
        var settings = Bind(BeforeRotation());

        Assert.Equal("MainIntegration", settings.ApiKeys[0].Name);
        Assert.Equal(OldKey, settings.ApiKeys[0].Key);
        Assert.Equal(["Admin", "ApiUser"], settings.ApiKeys[0].Roles);
    }

    [Fact]
    public void While_both_keys_are_configured_both_act_as_MainIntegration_with_its_roles()
    {
        var settings = Bind(AfterAddKey());
        var service = AuthServiceFor(settings);

        // The spare index has no appsettings.json entry: everything about the old key comes from web.config.
        Assert.Equal(4, settings.ApiKeys.Count);
        var old = service.ValidateApiKey(OldKey);
        var current = service.ValidateApiKey(NewKey);

        Assert.NotNull(old);
        Assert.NotNull(current);
        Assert.Equal("MainIntegration", old!.Name);
        Assert.Equal("MainIntegration", current!.Name);
        Assert.Equal(["Admin", "ApiUser"], old.Roles);
        Assert.Equal(["Admin", "ApiUser"], current.Roles);
        Assert.NotNull(service.ValidateApiKey(ListenerKey));
    }

    [Fact]
    public async Task While_both_keys_are_configured_api_keys_lists_MainIntegration_twice()
    {
        var result = await CheckAsync(Bind(AfterAddKey()));

        Assert.Equal(2, ((string[])result.Data["apiKeys"]).Count(summary => summary.StartsWith("MainIntegration|", StringComparison.Ordinal)));
        // The old key is within 14 days of expiring here, as it is when a rotation is left late.
        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task After_RetireOldKey_only_the_new_key_is_accepted_and_api_keys_is_healthy()
    {
        var settings = Bind(AfterRetireOldKey());
        var service = AuthServiceFor(settings);

        Assert.Null(service.ValidateApiKey(OldKey));
        Assert.Equal(["Admin", "ApiUser"], service.ValidateApiKey(NewKey)!.Roles);

        var result = await CheckAsync(settings);
        var mainIntegration = ((string[])result.Data["apiKeys"]).Where(summary => summary.StartsWith("MainIntegration|", StringComparison.Ordinal)).ToList();
        Assert.Single(mainIntegration);
        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public void Two_MainIntegration_keys_do_not_stop_the_rate_limiter_from_starting()
    {
        // It builds a lookup keyed by the key value; two different values under one name must not clash.
        var exception = Record.Exception(() => new ServiceCollection().AddApiRateLimiting(Bind(AfterAddKey())));

        Assert.Null(exception);
    }

    private static Task<HealthCheckResult> CheckAsync(SecuritySettings settings) =>
        new ApiKeyExpiryHealthCheck(new StaticOptionsMonitor<SecuritySettings>(settings))
            .CheckHealthAsync(new HealthCheckContext());

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<T, string?> listener) => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
