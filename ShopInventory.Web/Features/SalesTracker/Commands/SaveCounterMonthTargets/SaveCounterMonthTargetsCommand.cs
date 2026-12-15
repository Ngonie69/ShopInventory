using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Commands.SaveCounterMonthTargets;

/// <summary>
/// Replaces a month's targets: each outlet listed is set, any other the month had is cleared, and likewise the
/// Shamiso units targets with <paramref name="ProductLineUnits"/> when given.
/// </summary>
public sealed record SaveCounterMonthTargetsCommand(DateTime Month, List<CounterMonthTargetInput> Targets, List<ProductLineUnitsInput>? ProductLineUnits = null)
    : IRequest<ErrorOr<CounterMonthTargets>>;

public sealed class SaveCounterMonthTargetsHandler(HttpClient httpClient, ILogger<SaveCounterMonthTargetsHandler> logger)
    : IRequestHandler<SaveCounterMonthTargetsCommand, ErrorOr<CounterMonthTargets>>
{
    public Task<ErrorOr<CounterMonthTargets>> Handle(SaveCounterMonthTargetsCommand request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<CounterMonthTargets>(
            httpClient, logger, HttpMethod.Put, $"{SalesTrackerApi.Base}/targets",
            new { request.Month, request.Targets, request.ProductLineUnits },
            "save the shop and vending targets", cancellationToken);
}
