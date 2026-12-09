using System.Text;
using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview;

namespace ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerPreview;

/// <summary>The sales tracker email exactly as it would be sent, as HTML, without sending it.</summary>
public sealed record GetSalesTrackerPreviewQuery(string Cadence, DateTime Date) : IRequest<ErrorOr<string>>;

public sealed class GetSalesTrackerPreviewHandler(HttpClient httpClient, ILogger<GetSalesTrackerPreviewHandler> logger)
    : IRequestHandler<GetSalesTrackerPreviewQuery, ErrorOr<string>>
{
    public async Task<ErrorOr<string>> Handle(GetSalesTrackerPreviewQuery request, CancellationToken cancellationToken)
    {
        // Read as bytes: the helper parses anything else as JSON, and this answer is HTML.
        var html = await DesktopSalesReviewApi.SendAsync<byte[]>(
            httpClient, logger, HttpMethod.Get,
            $"{SalesTrackerApi.Base}/email-preview?cadence={Uri.EscapeDataString(request.Cadence)}&date={SalesTrackerApi.Day(request.Date)}",
            null, "build the sales tracker", cancellationToken);

        return html.IsError ? html.Errors : Encoding.UTF8.GetString(html.Value);
    }
}
