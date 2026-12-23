using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;

/// <summary>Switches the daily and monthly sales tracker emails on or off and sets who receives them and who is copied in.</summary>
public sealed record UpdateSalesTrackerEmailScheduleCommand(
    bool DailyEnabled, bool MonthlyEnabled, List<string> Recipients, List<string> Cc, List<string> Bcc)
    : IRequest<ErrorOr<SalesTrackerEmailSchedule>>;

public sealed class UpdateSalesTrackerEmailScheduleHandler(HttpClient httpClient, ILogger<UpdateSalesTrackerEmailScheduleHandler> logger)
    : IRequestHandler<UpdateSalesTrackerEmailScheduleCommand, ErrorOr<SalesTrackerEmailSchedule>>
{
    public Task<ErrorOr<SalesTrackerEmailSchedule>> Handle(UpdateSalesTrackerEmailScheduleCommand request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<SalesTrackerEmailSchedule>(
            httpClient, logger, HttpMethod.Put, $"{SalesTrackerApi.Base}/email-schedule",
            new { request.DailyEnabled, request.MonthlyEnabled, request.Recipients, request.Cc, request.Bcc },
            "save the sales tracker email schedule", cancellationToken);
}
