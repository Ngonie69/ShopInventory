using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>The sales tracker's figures for the month to <see cref="Date"/>, as the email and workbook are built from.</summary>
public sealed record GetSalesTrackerQuery(DateTime Date) : IRequest<ErrorOr<SalesTrackerReport>>;

public sealed class GetSalesTrackerHandler(HttpClient httpClient, ILogger<GetSalesTrackerHandler> logger)
    : IRequestHandler<GetSalesTrackerQuery, ErrorOr<SalesTrackerReport>>
{
    public Task<ErrorOr<SalesTrackerReport>> Handle(GetSalesTrackerQuery request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<SalesTrackerReport>(
            httpClient, logger, HttpMethod.Get, $"{SalesTrackerApi.Base}?date={SalesTrackerApi.Day(request.Date)}",
            null, "read the sales tracker", cancellationToken);
}
