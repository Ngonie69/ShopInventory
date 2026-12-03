using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.MarketBreakages.Queries.GetMarketBreakageStock;

/// <summary>
/// What the report's van holds of each item on it, read live from SAP: the stock the transfer to
/// returns would take, so the office can see a short line before it confirms rather than after.
/// <c>ExtraItemCodes</c> are products the office is adding to the count that are not on the report
/// yet, read with the rest.
/// </summary>
public sealed record GetMarketBreakageStockQuery(int BreakageId, IReadOnlyList<string>? ExtraItemCodes = null)
    : IRequest<ErrorOr<MarketBreakageStockDto>>;
