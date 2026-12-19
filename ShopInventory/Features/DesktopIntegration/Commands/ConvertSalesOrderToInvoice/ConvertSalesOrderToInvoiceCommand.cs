using ShopInventory.DTOs;
using ErrorOr;
using MediatR;

namespace ShopInventory.Features.DesktopIntegration.Commands.ConvertSalesOrderToInvoice;

/// <param name="Request">The sales order to convert, with the caller's reference and the invoice's dates and lines.</param>
/// <param name="CreatedBy">The user the invoice is made for; recorded as anonymous when null.</param>
/// <param name="SignBeforeAnswering">
/// Whether the invoice is fiscalised in the request, before the caller is answered, and handed to the queue
/// already signed — the way a direct van sale is. Set by the van route, whose rep is at the counter waiting
/// for the receipt to print. Other callers leave it off and the queue signs the invoice later.
/// </param>
/// <param name="RefuseOtherCurrency">
/// Whether to refuse a request whose currency is not the order's, instead of invoicing in the request's. Set
/// by the van route, whose handset says USD whatever the order is in. Other callers leave it off: the
/// currency they send is one they chose.
/// </param>
public sealed record ConvertSalesOrderToInvoiceCommand(
    ConvertSalesOrderToInvoiceRequest Request,
    string? CreatedBy,
    bool SignBeforeAnswering = false,
    bool RefuseOtherCurrency = false
) : IRequest<ErrorOr<ConvertSalesOrderToInvoiceResponseDto>>;
