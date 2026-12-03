using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakageStock;

public sealed class GetMarketBreakageStockHandler(
    IMarketBreakageService breakageService,
    ILogger<GetMarketBreakageStockHandler> logger)
    : IRequestHandler<GetMarketBreakageStockQuery, ErrorOr<MarketBreakageStockDto>>
{
    public async Task<ErrorOr<MarketBreakageStockDto>> Handle(
        GetMarketBreakageStockQuery request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (success, message, stock) = await breakageService.GetStockAsync(request.Id, request.ExtraItemCodes);
            return success && stock is not null ? stock : Errors.MarketBreakage.StockFailed(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reading van stock for market breakage report {Id}", request.Id);
            return Errors.MarketBreakage.StockFailed("The van's stock could not be read.");
        }
    }
}
