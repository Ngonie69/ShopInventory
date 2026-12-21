using ErrorOr;
using MediatR;
using ShopInventory.Common.Security;
using ShopInventory.DTOs;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByCustomer;

public sealed record GetInvoicesByCustomerQuery(
    string CardCode,
    CallerAccount Caller,
    DateTime? FromDate = null,
    DateTime? ToDate = null
) : IRequest<ErrorOr<List<InvoiceDto>>>;
