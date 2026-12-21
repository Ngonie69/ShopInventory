using System.Text.Json;
using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Data;
using ShopInventory.Models;

namespace ShopInventory.Features.UserManagement;

/// <summary>
/// What an account that manages users may do to another account. A user-management permission is not
/// an administrator: it does not reach the accounts that hold every permission, and it hands out no
/// permission its holder does not have.
/// </summary>
/// <remarks>
/// An administrator is not limited here, and neither is a service caller, which names no account.
/// The narrower rules for POD operators and sales reps stay in the handlers.
/// </remarks>
public static class AccountEditLimits
{
    private static bool HoldsEverything(string? role) =>
        string.Equals(role?.Trim(), ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role?.Trim(), ApplicationRoles.ApiUser, StringComparison.OrdinalIgnoreCase);

    private static bool IsAdmin(string? role) =>
        string.Equals(role?.Trim(), ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase);

    /// <summary>For an action on an existing account that changes neither its role nor its permissions.</summary>
    public static async Task<Error?> CheckTargetAsync(
        ApplicationDbContext context, CallerAccount caller, Guid targetId, CancellationToken cancellationToken)
    {
        if (caller.IsServiceCaller || IsAdmin(caller.Role))
        {
            return null;
        }

        var targetRole = await context.Users.AsNoTracking()
            .Where(user => user.Id == targetId)
            .Select(user => user.Role)
            .FirstOrDefaultAsync(cancellationToken);

        return HoldsEverything(targetRole) ? Errors.UserManagement.OnlyAdminManagesAdmins : null;
    }

    /// <summary>
    /// For creating an account, or changing one's role or permissions.
    /// </summary>
    /// <param name="target">The account as it stands, or null when it is being created.</param>
    /// <param name="requestedRole">The role asked for, or null to keep the current one.</param>
    /// <param name="requestedPermissions">The permissions asked for, or null to keep the current ones.</param>
    public static async Task<Error?> CheckChangeAsync(
        ApplicationDbContext context,
        Guid callerId,
        User? target,
        string? requestedRole,
        IReadOnlyCollection<string>? requestedPermissions,
        CancellationToken cancellationToken)
    {
        var caller = await context.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == callerId, cancellationToken);

        if (caller is null)
        {
            return Errors.UserManagement.Unauthenticated;
        }

        if (IsAdmin(caller.Role))
        {
            return null;
        }

        if (HoldsEverything(target?.Role) || HoldsEverything(requestedRole))
        {
            return Errors.UserManagement.OnlyAdminManagesAdmins;
        }

        var role = string.IsNullOrWhiteSpace(requestedRole) ? target?.Role : requestedRole.Trim();
        if (target?.Id == callerId && !string.Equals(role, target.Role, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.UserManagement.CannotChangeOwnRole;
        }

        if (requestedPermissions is not { Count: > 0 })
        {
            return null;
        }

        // What the account has already, and what its role brings, is not being handed out by the caller:
        // the permissions window sends the whole ticked list back.
        var allowed = Held(caller).ToHashSet(StringComparer.OrdinalIgnoreCase);
        allowed.UnionWith(Permission.GetDefaultPermissionsForRole(role ?? string.Empty));
        if (target is not null)
        {
            allowed.UnionWith(Held(target));
        }

        return requestedPermissions.All(allowed.Contains)
            ? null
            : Errors.UserManagement.CannotGrantPermissionNotHeld;
    }

    private static IEnumerable<string> Held(User user)
    {
        var held = user.GetAllRoles().SelectMany(Permission.GetDefaultPermissionsForRole);
        if (string.IsNullOrWhiteSpace(user.Permissions))
        {
            return held;
        }

        try
        {
            return held.Concat(JsonSerializer.Deserialize<List<string>>(user.Permissions) ?? []);
        }
        catch (JsonException)
        {
            return held;
        }
    }
}
