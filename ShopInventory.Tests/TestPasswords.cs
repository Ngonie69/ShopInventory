using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Password;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Builds the staff password writer for a fixture that has a context and no container.
/// </summary>
internal static class TestPasswords
{
    public static UserPasswords For(
        ApplicationDbContext context,
        PasswordPolicySettings? settings = null,
        TimeProvider? clock = null,
        SignInThrottle? signInThrottle = null) =>
        new(context, new FixedPasswordPolicy(settings ?? new PasswordPolicySettings()), clock ?? TimeProvider.System,
            signInThrottle ?? new SignInThrottle());
}

/// <summary>Password policy settings that do not change unless the test changes them.</summary>
internal sealed class FixedPasswordPolicy(PasswordPolicySettings value) : IOptionsMonitor<PasswordPolicySettings>
{
    public PasswordPolicySettings CurrentValue => value;

    public PasswordPolicySettings Get(string? name) => value;

    public IDisposable? OnChange(Action<PasswordPolicySettings, string?> listener) => null;
}
