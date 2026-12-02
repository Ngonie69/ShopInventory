using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.MarketBreakages.Queries.GetMarketBreakageStock;

/// <summary>
/// What the report's van holds of each item on it, read live from SAP: the stock the transfer to
/// returns would take, so the office can see a short line before it confirms rather than after.
/// </summary>
public sealed record GetMarketBreakageStockQuery(int BreakageId) : IRequest<ErrorOr<MarketBreakageStockDto>>;
