using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Stock;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.MarketBreakages.Queries.GetMarketBreakageStock;

/// <summary>
/// Reads the van's stock of every item on a breakage report.
/// </summary>
/// <remarks>
/// <para>Measured the way the confirm measures it, so the figure on screen is the one the transfer
/// is held to: SAP's In Stock in the report's van, less what a till has sold there that SAP has not
/// been told about yet (<see cref="IUnpostedTillClaims"/>), never below zero.</para>
///
/// <para>A van SAP did not answer for is reported as unread rather than as empty: telling the office
/// the van holds nothing when it was never asked is how a good count gets cut down.</para>
/// </remarks>
public sealed class GetMarketBreakageStockHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IUnpostedTillClaims tillClaims,
    IOptions<SAPSettings> sapSettings,
    ILogger<GetMarketBreakageStockHandler> logger)
    : IRequestHandler<GetMarketBreakageStockQuery, ErrorOr<MarketBreakageStockDto>>
{
    public async Task<ErrorOr<MarketBreakageStockDto>> Handle(
        GetMarketBreakageStockQuery query,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
            return Errors.MarketBreakage.SapDisabled;

        var report = await context.MarketBreakages
            .AsNoTracking()
            .Where(breakage => breakage.Id == query.BreakageId)
            .Select(breakage => new
            {
                breakage.VanWarehouseCode,
                ItemCodes = breakage.Lines.Select(line => line.ItemCode).ToList()
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (report is null)
            return Errors.MarketBreakage.NotFound(query.BreakageId);

        var van = report.VanWarehouseCode.Trim();
        var codes = report.ItemCodes
            .Concat(query.ExtraItemCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<StockQuantityDto>? stock = null;
        if (codes.Count > 0)
        {
            try
            {
                stock = await sapClient.GetStockQuantitiesForItemsInWarehouseAsync(van, codes, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Could not read stock in {Warehouse} for market breakage {BreakageId}", van, query.BreakageId);
            }
        }

        var held = await tillClaims.ForWarehouseAsync(van, cancellationToken);
        var read = codes.Count == 0 || stock is not null;

        return new MarketBreakageStockDto
        {
            BreakageId = query.BreakageId,
            WarehouseCode = van,
            CheckedAtUtc = DateTime.UtcNow,
            StockWasRead = read,
            Items = codes
                .Select(code =>
                {
                    // An item SAP has no row for in this warehouse holds none of it.
                    decimal? inStock = stock is null
                        ? null
                        : stock.Where(row => string.Equals(row.ItemCode, code, StringComparison.OrdinalIgnoreCase))
                            .Sum(row => row.InStock);
                    var heldByTills = held.TryGetValue(code, out var claim) ? claim : 0m;

                    return new MarketBreakageItemStockDto
                    {
                        ItemCode = code,
                        InStock = inStock,
                        HeldByTills = heldByTills,
                        Available = inStock is { } onHand ? Math.Max(0m, onHand - heldByTills) : null
                    };
                })
                .ToList()
        };
    }
}
