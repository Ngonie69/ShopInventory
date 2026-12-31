using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Health;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A service key is rotated without a gap by running two keys under one name for a while:
/// the new key is added next to the old one, the caller is switched to it, and only then is the old
/// one removed. See docs/operations/transfer-listener-api-key-rotation.md and
/// scripts/Rotate-TransferListenerApiKey.ps1. These tests hold the API to what that relies on.
/// </summary>
public sealed class ApiKeyRotationTests
{
    private const string OldKey = "old-transfer-listener-key-0000000000000000000000000000000000";
    private const string NewKey = "new-transfer-listener-key-1111111111111111111111111111111111";

    private static ApiKeyConfig TransferListenerKey(string key, DateTime expiresAt) => new()
    {
        Name = "TransferEventListener",
        Key = key,
        Roles = ["ApiUser"],
        IsActive = true,
        ExpiresAt = expiresAt
    };

    private static SecuritySettings Settings(params ApiKeyConfig[] keys) => new() { ApiKeys = [.. keys] };

    // ValidateApiKey reads only the key table built in the constructor, so nothing else is needed.
    private static AuthService AuthServiceFor(SecuritySettings settings) => new(
        null!,
        Options.Create(new JwtSettings()),
        Options.Create(settings),
        new CapturingLogger<AuthService>(),
        StubProxy.Unused<ITwoFactorPendingStore>(),
        StubProxy.Unused<ITwoFactorService>(),
        null!,
        new SignInThrottle());

    [Fact]
    public void Both_keys_of_one_name_are_accepted_while_the_caller_switches()
    {
        var service = AuthServiceFor(Settings(
            TransferListenerKey(OldKey, DateTime.UtcNow.AddDays(8)),
            TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90))));

        var old = service.ValidateApiKey(OldKey);
        var current = service.ValidateApiKey(NewKey);

        Assert.NotNull(old);
        Assert.NotNull(current);
        Assert.Equal("TransferEventListener", old!.Name);
        Assert.Equal("TransferEventListener", current!.Name);
        Assert.Equal(["ApiUser"], current.Roles);
    }

    [Fact]
    public void Once_the_old_key_expires_only_the_new_one_is_accepted()
    {
        var service = AuthServiceFor(Settings(
            TransferListenerKey(OldKey, DateTime.UtcNow.AddMinutes(-1)),
            TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90))));

        Assert.Null(service.ValidateApiKey(OldKey));
        Assert.NotNull(service.ValidateApiKey(NewKey));
    }

    [Fact]
    public void A_retired_key_is_refused()
    {
        var retired = TransferListenerKey(OldKey, DateTime.UtcNow.AddDays(8));
        retired.IsActive = false;
        var service = AuthServiceFor(Settings(retired, TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90))));

        Assert.Null(service.ValidateApiKey(OldKey));
        Assert.NotNull(service.ValidateApiKey(NewKey));
    }

    [Fact]
    public async Task The_health_check_stays_degraded_until_the_old_key_is_removed()
    {
        var both = await CheckAsync(Settings(
            TransferListenerKey(OldKey, DateTime.UtcNow.AddDays(8)),
            TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90))));
        Assert.Equal(HealthStatus.Degraded, both.Status);
        Assert.Equal(2, ((string[])both.Data["apiKeys"]).Count(summary => summary.StartsWith("TransferEventListener|")));

        // Removed from web.config, the entry falls back to appsettings.json's, which has no key value.
        var emptied = TransferListenerKey(string.Empty, default);
        emptied.ExpiresAt = null;
        var after = await CheckAsync(Settings(emptied, TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90))));
        Assert.Equal(HealthStatus.Healthy, after.Status);
    }

    [Fact]
    public void Two_keys_of_one_name_do_not_stop_the_rate_limiter_from_starting()
    {
        var services = new ServiceCollection();

        var exception = Record.Exception(() => services.AddApiRateLimiting(Settings(
            TransferListenerKey(OldKey, DateTime.UtcNow.AddDays(8)),
            TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(90)))));

        Assert.Null(exception);
    }

    [Fact]
    public async Task A_key_kept_as_its_hash_works_and_the_hash_itself_does_not()
    {
        var settings = Settings(TransferListenerKey(ApiKeyHash.Of(NewKey), DateTime.UtcNow.AddDays(90)));
        var service = AuthServiceFor(settings);

        Assert.DoesNotContain(NewKey, settings.ApiKeys[0].Key);
        Assert.Equal("TransferEventListener", service.ValidateApiKey(NewKey)?.Name);
        Assert.Null(service.ValidateApiKey(ApiKeyHash.Of(NewKey)));
        Assert.Null(service.ValidateApiKey(OldKey));

        var check = await CheckAsync(settings);
        Assert.Single((string[])check.Data["apiKeys"]);
    }

    [Fact]
    public void The_hash_is_the_one_the_rotation_scripts_write()
    {
        // printf %s abc | sha256sum
        const string expected = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        Assert.Equal(expected, ApiKeyHash.Of("abc"));
        Assert.Equal(expected, ApiKeyHash.FromConfiguration("abc"));
        Assert.Equal(expected, ApiKeyHash.FromConfiguration(expected.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("sha256:")]
    [InlineData("sha256:1234")]
    [InlineData("sha256:zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    public void A_mistyped_hash_is_not_a_key(string configured)
    {
        var service = AuthServiceFor(Settings(TransferListenerKey(configured, DateTime.UtcNow.AddDays(90))));

        Assert.Null(service.ValidateApiKey(configured));
    }

    [Fact]
    public void One_key_configured_twice_does_not_stop_the_rate_limiter_from_starting()
    {
        var exception = Record.Exception(() => new ServiceCollection().AddApiRateLimiting(Settings(
            TransferListenerKey(NewKey, DateTime.UtcNow.AddDays(8)),
            TransferListenerKey(ApiKeyHash.Of(NewKey), DateTime.UtcNow.AddDays(90)))));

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
