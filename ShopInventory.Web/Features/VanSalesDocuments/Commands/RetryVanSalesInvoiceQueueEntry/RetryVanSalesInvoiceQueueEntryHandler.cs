using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.RetryVanSalesInvoiceQueueEntry;

/// <summary>
/// Sends the retry through the desktop integration queue endpoint and hands back the API's own answer.
/// </summary>
public sealed class RetryVanSalesInvoiceQueueEntryHandler(
    IDesktopIntegrationService desktop,
    ILogger<RetryVanSalesInvoiceQueueEntryHandler> logger
) : IRequestHandler<RetryVanSalesInvoiceQueueEntryCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(
        RetryVanSalesInvoiceQueueEntryCommand request,
        CancellationToken cancellationToken)
    {
        var error = await desktop.RetryQueuedInvoiceWithReasonAsync(request.QueueReference, cancellationToken);

        if (error is not null)
        {
            logger.LogWarning(
                "Queue entry {QueueReference} of van invoice {Reference} was not retried: {Error}",
                request.QueueReference,
                request.Reference,
                error);

            return Errors.VanSalesDocument.QueueRetryFailed(error);
        }

        logger.LogInformation(
            "Queue entry {QueueReference} of van invoice {Reference} put back in line from the drawer",
            request.QueueReference,
            request.Reference);

        return Result.Success;
    }
}
