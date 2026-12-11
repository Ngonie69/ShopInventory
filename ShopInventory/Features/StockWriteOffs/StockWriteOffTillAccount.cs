using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;

namespace ShopInventory.Features.StockWriteOffs;

/// <summary>
/// The till account reporting wastage, and the one warehouse it may report it for.
/// </summary>
/// <param name="UserId">The signed-in account.</param>
/// <param name="UserName">The name the request is recorded under.</param>
/// <param name="ShopName">The account's shop, for messages.</param>
/// <param name="WarehouseCode">The shop's warehouse: the only one this till may write stock off.</param>
public sealed record StockWriteOffTillAccount(Guid UserId, string UserName, string ShopName, string WarehouseCode)
{
    /// <summary>
    /// Reads the account and its shop, or says why this account may not report write-offs at all.
    /// </summary>
    /// <remarks>
    /// Keyed on the assigned shop rather than on the role, as <c>SellingAccountResolver</c> and
    /// <c>DesktopSalesReadScopeResolver</c> are, so a legacy till still holding <c>Cashier</c> is
    /// confined the same way the moment it is pointed at a shop. Unlike them there is no fallback to
    /// warehouses on the account itself: a write-off destroys stock, so an account not bound to a shop
    /// is refused rather than trusted with whichever warehouse its own columns name. Only the warehouse
    /// is read off the shop — a write-off has no business partner, so a shop missing one is still a
    /// shop that can report wastage.
    /// </remarks>
    public static async Task<ErrorOr<StockWriteOffTillAccount>> ResolveAsync(
        ApplicationDbContext context,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var account = await context.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new
            {
                user.IsActive,
                user.FirstName,
                user.LastName,
                user.Username,
                user.ShopId,
                ShopName = user.Shop == null ? null : user.Shop.Name,
                ShopCode = user.Shop == null ? null : user.Shop.Code,
                ShopIsActive = user.Shop != null && user.Shop.IsActive,
                ShopWarehouse = user.Shop == null ? null : user.Shop.WarehouseCode
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null || !account.IsActive)
            return Errors.StockWriteOff.TillAccountInactive;

        if (account.ShopId is null || (account.ShopName is null && account.ShopCode is null))
            return Errors.StockWriteOff.TillNotAssignedToShop;

        var shopName = string.IsNullOrWhiteSpace(account.ShopName) ? account.ShopCode! : account.ShopName;

        if (!account.ShopIsActive)
            return Errors.StockWriteOff.TillShopInactive(shopName);

        var warehouse = account.ShopWarehouse?.Trim();
        if (string.IsNullOrWhiteSpace(warehouse))
            return Errors.StockWriteOff.TillShopHasNoWarehouse(shopName);

        var fullName = string.Join(" ", new[] { account.FirstName, account.LastName }
            .Where(value => !string.IsNullOrWhiteSpace(value))).Trim();

        return new StockWriteOffTillAccount(
            userId,
            string.IsNullOrWhiteSpace(fullName) ? account.Username : fullName,
            shopName,
            warehouse);
    }
}
