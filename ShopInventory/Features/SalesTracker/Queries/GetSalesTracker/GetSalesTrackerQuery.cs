using ErrorOr;
using MediatR;

namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>
/// The shops and vending centres against their month's targets, from the first of the month to
/// <paramref name="AsOf"/>.
/// </summary>
public sealed record GetSalesTrackerQuery(DateTime AsOf) : IRequest<ErrorOr<SalesTrackerReport>>;
