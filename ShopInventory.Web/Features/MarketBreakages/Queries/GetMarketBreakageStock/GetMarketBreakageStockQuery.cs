using ErrorOr;
using MediatR;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakageStock;

/// <summary>
/// What the report's van holds of each item on it, and of <c>ExtraItemCodes</c>: products the office
/// is adding to the count that are not on the report yet.
/// </summary>
public sealed record GetMarketBreakageStockQuery(int Id, IReadOnlyCollection<string>? ExtraItemCodes = null)
    : IRequest<ErrorOr<MarketBreakageStockDto>>;
