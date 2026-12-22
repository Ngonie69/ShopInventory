using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Data;
using ShopInventory.Models;

namespace ShopInventory.Authentication;

/// <summary>Whether the account behind a staff token is still the one the token describes.</summary>
public interface IStaffAccountCheck
{
    /// <summary>False when the account is gone, disabled, or holds other roles than the token names.</summary>
    Task<bool> StillMatchesAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}

/// <summary>
/// A token carries the roles its account had when it was issued and lives for an hour. Role gates read the
/// token, so without this a demoted or disabled account kept its access until the token ran out.
/// </summary>
/// <remarks>
/// The account is read at most every <see cref="KeptFor"/> per user. When the database does not answer, the
/// token is believed: it was validly issued, and refusing it would sign every till out for a fault that has
/// nothing to do with who they are. A lockout is not looked at: it stops new sign-ins, not open ones.
/// </remarks>
public sealed class StaffAccountCheck(
    IServiceScopeFactory scopes,
    IMemoryCache cache,
    TimeProvider clock,
    ILogger<StaffAccountCheck> logger) : IStaffAccountCheck
{
    internal static readonly TimeSpan KeptFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Two reads this close together would see the same thing.</summary>
    private static readonly TimeSpan JustRead = TimeSpan.FromSeconds(1);

    public async Task<bool> StillMatchesAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return false;
        }

        var roles = principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var key = $"staff-account-check:{userId}";
        if (cache.TryGetValue(key, out Account? kept) && kept is not null)
        {
            // A mismatch is looked up again before it counts: the account may have changed since this was
            // kept, and the token be the newer of the two.
            if (kept.Allows(roles) || clock.GetUtcNow() - kept.ReadAt < JustRead)
            {
                return kept.Allows(roles);
            }
        }

        try
        {
            using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limited.CancelAfter(ReadTimeout);

            await using var scope = scopes.CreateAsyncScope();
            var row = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users
                .AsNoTracking()
                .Where(user => user.Id == userId)
                .Select(user => new { user.IsActive, user.Role, user.AdditionalRoles })
                .FirstOrDefaultAsync(limited.Token);

            var account = new Account(
                row?.IsActive == true,
                row is null ? [] : [row.Role, .. User.ParseAdditionalRoles(row.AdditionalRoles)],
                clock.GetUtcNow());
            cache.Set(key, account, KeptFor);

            var allowed = account.Allows(roles);
            if (!allowed)
            {
                logger.LogInformation("Token for user {UserId} refused: the account is {State}",
                    userId, account.IsActive ? "on other roles now" : "disabled or gone");
            }

            return allowed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The account behind a token could not be checked; the token is accepted as issued");
            return true;
        }
    }

    private sealed record Account(bool IsActive, IReadOnlyList<string> Roles, DateTimeOffset ReadAt)
    {
        public bool Allows(HashSet<string> tokenRoles) =>
            IsActive && tokenRoles.SetEquals(Roles.Where(role => !string.IsNullOrWhiteSpace(role)));
    }
}
