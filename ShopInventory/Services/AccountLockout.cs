using ShopInventory.Configuration;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// The count of failed sign-ins kept on the account itself, which locks it from every address.
/// </summary>
/// <remarks>
/// A wrong password, a wrong two-factor code and a wrong current password all spend the same count.
/// <see cref="SignInThrottle"/> keeps the other one, per name from an address.
/// </remarks>
public static class AccountLockout
{
    /// <summary>
    /// Counts one failure against <paramref name="user"/>, and locks the account at the limit.
    /// The caller saves.
    /// </summary>
    /// <remarks>
    /// A lockout that has run its course starts the count again. The count used to be kept, so after a
    /// first lockout every single wrong password locked the account for another
    /// <see cref="SecuritySettings.LockoutDurationMinutes"/>: on 2026-12-31 one mistyped password locked
    /// somebody out "after 10 failed attempts".
    /// </remarks>
    /// <returns>True when this failure locked the account.</returns>
    public static bool RecordFailure(User user, SecuritySettings settings, DateTime nowUtc)
    {
        if (user.LockoutEnd is { } until && until <= nowUtc)
        {
            user.FailedLoginAttempts = 0;
            user.LockoutEnd = null;
        }

        user.FailedLoginAttempts++;
        if (user.FailedLoginAttempts < settings.MaxFailedLoginAttempts)
        {
            return false;
        }

        user.LockoutEnd = nowUtc.AddMinutes(settings.LockoutDurationMinutes);
        return true;
    }
}
