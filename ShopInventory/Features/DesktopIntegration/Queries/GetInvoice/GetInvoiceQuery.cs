using ErrorOr;
using MediatR;
using ShopInventory.Common.Security;
using ShopInventory.DTOs;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetInvoice;

public sealed record GetInvoiceQuery(
    int DocEntry,
    CallerAccount Caller
) : IRequest<ErrorOr<InvoiceDto>>;
