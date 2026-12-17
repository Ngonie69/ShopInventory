using ErrorOr;
using MediatR;

namespace ShopInventory.Features.VanSalesDocuments.Commands.CloseUnsignedVanSale;

/// <summary>
/// Close an online van sale that never signed as not a sale, so nothing signs it later.
/// </summary>
/// <param name="CallerUserId">The account closing it, whose own role must be Admin.</param>
/// <param name="Reference">The van order the sale was posted under.</param>
/// <param name="Reason">Why it is not a sale, in the closer's words.</param>
public sealed record CloseUnsignedVanSaleCommand(Guid CallerUserId, string Reference, string? Reason)
    : IRequest<ErrorOr<CloseUnsignedVanSaleResult>>;

/// <param name="Reference">The van order.</param>
/// <param name="SaleNumber">The number the handset showed the rep, e.g. INV48190.</param>
/// <param name="ClosedAtUtc">When it was closed.</param>
/// <param name="ReleasedStock">Whether a stock hold was still standing and was released.</param>
public sealed record CloseUnsignedVanSaleResult(
    string Reference,
    string SaleNumber,
    DateTime ClosedAtUtc,
    bool ReleasedStock);
