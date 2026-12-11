using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.Quotations.Commands.ConvertSapQuotationToSalesOrder;

/// <summary>
/// Converts the quotation that was posted to SAP as <paramref name="DocEntry"/>. Kept apart from
/// <c>ConvertToSalesOrderCommand</c>, which takes the local Id, so the two keys are never confused.
/// </summary>
public sealed record ConvertSapQuotationToSalesOrderCommand(
    int DocEntry,
    Guid UserId
) : IRequest<ErrorOr<SalesOrderDto>>;
