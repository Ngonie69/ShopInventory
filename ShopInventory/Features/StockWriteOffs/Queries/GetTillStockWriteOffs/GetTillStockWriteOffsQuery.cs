using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.StockWriteOffs.Queries.GetTillStockWriteOffs;

/// <summary>
/// The write-offs reported from the caller's shop's tills in the last <paramref name="Days"/> days,
/// newest first, with their lines and what the office decided.
/// </summary>
/// <param name="UserId">The till account, from the token. Its shop decides the warehouse.</param>
/// <param name="Days">How far back to read, 1 to 90.</param>
public sealed record GetTillStockWriteOffsQuery(Guid UserId, int Days = 30)
    : IRequest<ErrorOr<TillStockWriteOffListDto>>;
