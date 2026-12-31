using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.Invoices.Queries.GetInvoiceByDocNum;

/// <param name="DocNum">The SAP document number of the invoice.</param>
/// <param name="RequestingUserId">Who is asking, when what they may see is limited.</param>
/// <param name="RestrictToAssignedCustomers">Whether only an invoice of the caller's own customers is found.</param>
/// <param name="InDocumentCurrency">
/// Whether a ZiG invoice's amounts come back in ZiG, with <see cref="InvoiceDto.AmountsCurrency"/> saying so.
/// Off by default: they are US dollars, and fiscalisation reads them as that.
/// </param>
public sealed record GetInvoiceByDocNumQuery(
	int DocNum,
	Guid? RequestingUserId = null,
	bool RestrictToAssignedCustomers = false,
	bool InDocumentCurrency = false
) : IRequest<ErrorOr<InvoiceDto>>;
