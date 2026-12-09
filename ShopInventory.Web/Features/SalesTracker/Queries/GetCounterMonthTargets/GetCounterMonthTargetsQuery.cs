using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Queries.GetCounterMonthTargets;

/// <summary>A month's shop and vending targets, with every outlet that could be given one.</summary>
public sealed record GetCounterMonthTargetsQuery(DateTime Month) : IRequest<ErrorOr<CounterMonthTargets>>;

public sealed class GetCounterMonthTargetsHandler(HttpClient httpClient, ILogger<GetCounterMonthTargetsHandler> logger)
    : IRequestHandler<GetCounterMonthTargetsQuery, ErrorOr<CounterMonthTargets>>
{
    public Task<ErrorOr<CounterMonthTargets>> Handle(GetCounterMonthTargetsQuery request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<CounterMonthTargets>(
            httpClient, logger, HttpMethod.Get, $"{SalesTrackerApi.Base}/targets?month={SalesTrackerApi.Day(request.Month)}",
            null, "load the shop and vending targets", cancellationToken);
}
