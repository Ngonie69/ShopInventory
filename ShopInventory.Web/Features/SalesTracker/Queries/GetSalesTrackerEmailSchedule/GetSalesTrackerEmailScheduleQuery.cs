using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;

/// <summary>Whether the daily and monthly sales tracker emails are on, and who gets them.</summary>
public sealed record GetSalesTrackerEmailScheduleQuery : IRequest<ErrorOr<SalesTrackerEmailSchedule>>;

public sealed class GetSalesTrackerEmailScheduleHandler(HttpClient httpClient, ILogger<GetSalesTrackerEmailScheduleHandler> logger)
    : IRequestHandler<GetSalesTrackerEmailScheduleQuery, ErrorOr<SalesTrackerEmailSchedule>>
{
    public Task<ErrorOr<SalesTrackerEmailSchedule>> Handle(GetSalesTrackerEmailScheduleQuery request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<SalesTrackerEmailSchedule>(
            httpClient, logger, HttpMethod.Get, $"{SalesTrackerApi.Base}/email-schedule",
            null, "load the sales tracker email schedule", cancellationToken);
}
