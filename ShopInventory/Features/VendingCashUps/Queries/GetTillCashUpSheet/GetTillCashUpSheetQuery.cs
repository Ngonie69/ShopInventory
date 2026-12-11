using ErrorOr;
using MediatR;

namespace ShopInventory.Features.VendingCashUps.Queries.GetTillCashUpSheet;

/// <summary>
/// A till's own day for its cash-up screen: the signed-in account as the cashier, at the warehouse it
/// sells from. <see cref="BusinessDate"/> null is today in CAT.
/// </summary>
public sealed record GetTillCashUpSheetQuery(
    Guid? CallerUserId,
    DateTime? BusinessDate
) : IRequest<ErrorOr<VendingCashUpSheetDto>>;
