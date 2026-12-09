using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerWorkbook;

/// <summary>The sales tracker to <see cref="Date"/> as the Excel workbook the email attaches.</summary>
public sealed record GetSalesTrackerWorkbookQuery(DateTime Date) : IRequest<ErrorOr<byte[]>>;

public sealed class GetSalesTrackerWorkbookHandler(HttpClient httpClient, ILogger<GetSalesTrackerWorkbookHandler> logger)
    : IRequestHandler<GetSalesTrackerWorkbookQuery, ErrorOr<byte[]>>
{
    public Task<ErrorOr<byte[]>> Handle(GetSalesTrackerWorkbookQuery request, CancellationToken cancellationToken) =>
        DesktopSalesReviewApi.SendAsync<byte[]>(
            httpClient, logger, HttpMethod.Get, $"{SalesTrackerApi.Base}/workbook?date={SalesTrackerApi.Day(request.Date)}",
            null, "build the sales tracker workbook", cancellationToken);
}
