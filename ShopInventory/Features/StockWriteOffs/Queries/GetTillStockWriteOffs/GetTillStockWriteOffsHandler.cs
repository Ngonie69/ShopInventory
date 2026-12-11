using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.StockWriteOffs.Queries.GetTillStockWriteOffs;

/// <summary>
/// Reads the shop's till requests for the till, so it can show what it reported and what became of it.
/// </summary>
/// <remarks>
/// Every till at the shop sees every request the shop's tills made, because the stock is the shop's,
/// not the operator's. Write-offs the office raised on the Web out of the same warehouse are left out:
/// the till holds no right to read them, and they are not its reports.
/// </remarks>
public sealed class GetTillStockWriteOffsHandler(ApplicationDbContext context)
    : IRequestHandler<GetTillStockWriteOffsQuery, ErrorOr<TillStockWriteOffListDto>>
{
    public async Task<ErrorOr<TillStockWriteOffListDto>> Handle(
        GetTillStockWriteOffsQuery query,
        CancellationToken cancellationToken)
    {
        var account = await StockWriteOffTillAccount.ResolveAsync(context, query.UserId, cancellationToken);
        if (account.IsError)
            return account.Errors;

        var warehouse = account.Value.WarehouseCode;
        var since = DateTime.UtcNow.AddDays(-query.Days);

        var items = await context.StockWriteOffs
            .AsNoTracking()
            .Where(row => row.Source == StockWriteOffSources.Till
                && row.WarehouseCode == warehouse
                && row.CreatedAtUtc >= since)
            .OrderByDescending(row => row.CreatedAtUtc)
            .ThenByDescending(row => row.Id)
            .Select(StockWriteOffProjections.Detail)
            .ToListAsync(cancellationToken);

        return new TillStockWriteOffListDto { Items = items };
    }
}
