using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.StockWriteOffs.Commands.RejectStockWriteOff;

/// <summary>The office turning a till request, or a failed post, down. Nothing moves in SAP.</summary>
/// <param name="WriteOffId">The write-off to reject.</param>
/// <param name="Remarks">Why. Required: it is the only thing that tells the shop.</param>
/// <param name="UserId">The office account deciding, from the token.</param>
public sealed record RejectStockWriteOffCommand(
    int WriteOffId,
    string? Remarks,
    Guid UserId) : IRequest<ErrorOr<StockWriteOffResultDto>>;
