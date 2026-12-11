using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.StockWriteOffs.Commands.PostStockWriteOff;

/// <summary>
/// The office posting a recorded write-off to SAP by id — a till request, or a post that failed —
/// on the date stored with it.
/// </summary>
/// <param name="WriteOffId">The write-off to post.</param>
/// <param name="Remarks">Optional note kept with the decision.</param>
/// <param name="UserId">The office account deciding, from the token.</param>
public sealed record PostStockWriteOffCommand(
    int WriteOffId,
    string? Remarks,
    Guid UserId) : IRequest<ErrorOr<StockWriteOffResultDto>>;
