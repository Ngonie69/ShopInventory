using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.RetryVanSalesInvoiceQueueEntry;

/// <summary>
/// Put a van invoice's failed or parked queue entry back in line — the Exception Center's Retry, offered
/// from the invoice's drawer. The queue then signs and posts it; for an entry whose fiscal outcome was
/// unresolved, the posting job asks the device for an existing receipt before it signs anything.
/// </summary>
/// <param name="Reference">The van order, for the log.</param>
/// <param name="QueueReference">The queue entry's own reference, which the retry route is addressed by.</param>
public sealed record RetryVanSalesInvoiceQueueEntryCommand(string Reference, string QueueReference)
    : IRequest<ErrorOr<Success>>;
