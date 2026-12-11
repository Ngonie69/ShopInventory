using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;

namespace ShopInventory.Features.VendingCashUps.Queries.GetVendingCashUpSheet;

/// <summary>
/// One cashier's day for the office's capture and review form. The cashier is a vending till or a shop
/// till; with no count yet, the account says which, and so whose sales are expected.
/// </summary>
public sealed class GetVendingCashUpSheetHandler(ApplicationDbContext db)
    : IRequestHandler<GetVendingCashUpSheetQuery, ErrorOr<VendingCashUpSheetDto>>
{
    public async Task<ErrorOr<VendingCashUpSheetDto>> Handle(
        GetVendingCashUpSheetQuery query,
        CancellationToken cancellationToken)
    {
        var account = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == query.CashierUserId, cancellationToken);
        var accountSource = account is null ? null : VendingCashUpSources.ForAccount(account);
        var businessDate = query.BusinessDate.Date;
        var warehouse = VendingCashUpSheets.NormalizeWarehouse(query.WarehouseCode);

        var cashUp = await VendingCashUpSheets.FindAsync(
            db, query.CashierUserId, warehouse, businessDate, tracking: false, cancellationToken);

        // A cash-up outlives its cashier's account, so one on file is shown even when the account is gone.
        if (accountSource is null && cashUp is null)
        {
            return Errors.VendingCashUp.CashierNotFound;
        }

        return await VendingCashUpSheets.BuildAsync(
            db, query.CashierUserId, warehouse, businessDate, cashUp,
            cashUp?.Source ?? accountSource!, query.CallerUserId, cancellationToken);
    }
}
