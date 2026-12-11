using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Data;

namespace ShopInventory.Features.VendingCashUps.Queries.GetTillCashUpSheet;

/// <summary>
/// The office's sheet for one cashier-day, with the cashier and warehouse taken from the signed-in till
/// rather than asked for, so a till can only ever open its own drawer.
/// </summary>
public sealed class GetTillCashUpSheetHandler(ApplicationDbContext db)
    : IRequestHandler<GetTillCashUpSheetQuery, ErrorOr<VendingCashUpSheetDto>>
{
    public async Task<ErrorOr<VendingCashUpSheetDto>> Handle(
        GetTillCashUpSheetQuery query,
        CancellationToken cancellationToken)
    {
        if (query.CallerUserId is not { } callerId)
        {
            return Errors.VendingCashUp.SignedInUserRequired;
        }

        var till = await TillCashUpAccounts.LoadAsync(db, callerId, cancellationToken);
        if (till is null)
        {
            return Errors.VendingCashUp.SignedInUserRequired;
        }

        var drawer = TillCashUpAccounts.Resolve(till);
        if (drawer.IsError)
        {
            return drawer.Errors;
        }

        var today = VendingCashUpSheets.TodayCat();
        var businessDate = (query.BusinessDate ?? today).Date;
        if (businessDate > today)
        {
            return Errors.VendingCashUp.DateInFuture;
        }

        var (source, warehouse) = drawer.Value;
        var cashUp = await VendingCashUpSheets.FindAsync(db, till.Id, warehouse, businessDate, tracking: false, cancellationToken);

        return await VendingCashUpSheets.BuildAsync(
            db, till.Id, warehouse, businessDate, cashUp, source, till.Id, cancellationToken);
    }
}
