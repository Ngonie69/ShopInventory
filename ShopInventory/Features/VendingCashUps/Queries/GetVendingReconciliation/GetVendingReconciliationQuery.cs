using ErrorOr;
using MediatR;

namespace ShopInventory.Features.VendingCashUps.Queries.GetVendingReconciliation;

/// <summary>
/// Every cashier-day from <see cref="FromDate"/> to <see cref="ToDate"/> (both inclusive) that had till
/// sales or a cash-up of the kinds <see cref="Source"/> names, optionally at one warehouse.
/// </summary>
/// <remarks>
/// <see cref="Source"/> is <c>vending</c> (the default when blank: the vending depots, as this always
/// listed), <c>shop</c> (the shop tills) or <c>all</c>. See <see cref="VendingCashUpSourceFilter"/>.
/// </remarks>
public sealed record GetVendingReconciliationQuery(
    DateTime FromDate,
    DateTime ToDate,
    string? WarehouseCode,
    string? Source = null
) : IRequest<ErrorOr<VendingReconciliationDto>>;
