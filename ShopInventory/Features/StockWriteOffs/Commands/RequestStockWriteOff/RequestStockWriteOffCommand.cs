using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.StockWriteOffs.Commands.RequestStockWriteOff;

/// <summary>
/// Records wasted or damaged stock reported at a shop till, for the office to post or reject.
/// </summary>
/// <param name="Request">What spoiled or was damaged, when, and why.</param>
/// <param name="UserId">
/// The till account, from the token. Its shop decides the warehouse; the body may only agree with it.
/// </param>
public sealed record RequestStockWriteOffCommand(
    RequestStockWriteOffDto Request,
    Guid UserId) : IRequest<ErrorOr<StockWriteOffRequestResultDto>>;
