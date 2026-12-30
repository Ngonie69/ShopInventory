using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.Invoices.Queries.GetInvoiceByDocEntry;

/// <param name="DocEntry">The SAP document entry of the invoice.</param>
/// <param name="InDocumentCurrency">
/// Whether a ZiG invoice's amounts come back in ZiG, with <see cref="InvoiceDto.AmountsCurrency"/> saying so.
/// Off by default: they are US dollars, and fiscalisation reads them as that.
/// </param>
public sealed record GetInvoiceByDocEntryQuery(int DocEntry, bool InDocumentCurrency = false) : IRequest<ErrorOr<InvoiceDto>>;
