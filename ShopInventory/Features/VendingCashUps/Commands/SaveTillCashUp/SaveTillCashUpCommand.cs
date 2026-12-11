using ErrorOr;
using MediatR;
using ShopInventory.Features.VendingCashUps.Commands.SaveVendingCashUp;

namespace ShopInventory.Features.VendingCashUps.Commands.SaveTillCashUp;

/// <summary>
/// A till keys its own count. Saved as a <see cref="SaveVendingCashUpCommand"/> with the signed-in
/// account as both the cashier and the counter, at the warehouse the account sells from.
/// </summary>
/// <remarks>
/// <see cref="CashierUserId"/> and <see cref="WarehouseCode"/> need not be sent. When they are, they
/// must be the till's own: a till naming another cashier or warehouse is refused, not quietly moved
/// onto its own drawer, because a request like that is a client bug or a probe somebody should see.
/// </remarks>
public sealed record SaveTillCashUpCommand(
    Guid? CallerUserId,
    DateTime? BusinessDate,
    int ExpectedRevision,
    IReadOnlyList<SaveVendingCashUpCurrency> Currencies,
    IReadOnlyList<SaveVendingCashUpTender> Tenders,
    string? VarianceReason,
    string? Note,
    Guid? CashierUserId,
    string? WarehouseCode
) : IRequest<ErrorOr<VendingCashUpSheetDto>>;
