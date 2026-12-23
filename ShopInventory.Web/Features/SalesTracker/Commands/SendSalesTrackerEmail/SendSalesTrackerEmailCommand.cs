using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// Emails the sales tracker now, to the saved recipients, CC and BCC: daily for <see cref="AsOf"/> (today so far when
/// null), or monthly for <see cref="AsOf"/>'s month (last month when null).
/// </summary>
public sealed record SendSalesTrackerEmailCommand(string Cadence, DateTime? AsOf)
    : IRequest<ErrorOr<SalesTrackerEmailResult>>;

public sealed class SendSalesTrackerEmailHandler(HttpClient httpClient, ILogger<SendSalesTrackerEmailHandler> logger)
    : IRequestHandler<SendSalesTrackerEmailCommand, ErrorOr<SalesTrackerEmailResult>>
{
    public Task<ErrorOr<SalesTrackerEmailResult>> Handle(SendSalesTrackerEmailCommand request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<SalesTrackerEmailResult>(
            httpClient, logger, HttpMethod.Post, $"{SalesTrackerApi.Base}/email",
            new { request.Cadence, AsOf = request.AsOf?.Date, Recipients = (List<string>?)null },
            "send the sales tracker email", cancellationToken);
}
