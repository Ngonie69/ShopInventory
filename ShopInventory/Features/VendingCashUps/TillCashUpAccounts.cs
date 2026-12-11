using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Models;

namespace ShopInventory.Features.VendingCashUps;

/// <summary>
/// Whose drawer a till counts when it cashes up itself: its own account, at the one warehouse it sells
/// from.
/// </summary>
/// <remarks>
/// The warehouse comes off the account the way a sale's does (<see cref="SellingAccountResolver"/>):
/// an account pointed at a shop sells from the shop's warehouse, a cart vendor from the one warehouse
/// on its account. Nothing the till sends can change it, so a till cannot count another drawer by
/// naming one.
/// </remarks>
public static class TillCashUpAccounts
{
    /// <summary>The signed-in account with its shop, or null when it is gone or switched off.</summary>
    public static Task<User?> LoadAsync(ApplicationDbContext context, Guid userId, CancellationToken cancellationToken) =>
        context.Users
            .AsNoTracking()
            .Include(user => user.Shop)
            .FirstOrDefaultAsync(user => user.Id == userId && user.IsActive, cancellationToken);

    /// <summary>
    /// The kind of till and the warehouse an account counts its own drawer at, or why it has none.
    /// <paramref name="user"/> must have its <see cref="User.Shop"/> loaded.
    /// </summary>
    public static ErrorOr<(string Source, string WarehouseCode)> Resolve(User user)
    {
        var source = VendingCashUpSources.ForAccount(user);
        if (source is null)
        {
            return Errors.VendingCashUp.NoTillWarehouse(
                "This account is not a shop till or a vending till, so it has no drawer to cash up.");
        }

        if (user.ShopId is not null)
        {
            var shopWarehouse = user.Shop?.WarehouseCode?.Trim();
            if (string.IsNullOrWhiteSpace(shopWarehouse))
            {
                var shopName = user.Shop is null
                    ? "This till's shop"
                    : string.IsNullOrWhiteSpace(user.Shop.Name) ? user.Shop.Code : user.Shop.Name;
                return Errors.VendingCashUp.NoTillWarehouse($"{shopName} has no warehouse, so there is no drawer to cash up.");
            }

            return (source, VendingCashUpSheets.NormalizeWarehouse(shopWarehouse));
        }

        var assigned = SellingAccountResolver.ResolveAssignedWarehouse(user);
        if (assigned.IsError)
        {
            var count = user.GetWarehouseCodes().Count(code => !string.IsNullOrWhiteSpace(code));
            return Errors.VendingCashUp.NoTillWarehouse(count == 0
                ? "This account has no warehouse, so there is no drawer to cash up."
                : $"This account has {count} warehouses, so it is not clear which drawer to cash up.");
        }

        return (source, VendingCashUpSheets.NormalizeWarehouse(assigned.Value));
    }

    /// <summary>
    /// Whether the acting account may only ever count its own drawer: a till signed in as itself. An
    /// Admin is never confined, and an office Cashier — or a depot cashier who is a cart vendor with the
    /// Cashier role too — keys other tills' counts as before.
    /// </summary>
    public static bool CountsOwnDrawerOnly(User actor, bool mayCountOthers)
    {
        var roles = actor.GetAllRoles();
        if (roles.Contains(ApplicationRoles.Admin, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return actor.ShopId is not null || !mayCountOthers;
    }
}
