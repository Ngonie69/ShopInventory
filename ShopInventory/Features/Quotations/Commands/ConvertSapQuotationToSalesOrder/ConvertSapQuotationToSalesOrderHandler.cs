using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.DTOs;
using ShopInventory.Features.Quotations.Commands;
using ShopInventory.Services;

namespace ShopInventory.Features.Quotations.Commands.ConvertSapQuotationToSalesOrder;

public sealed class ConvertSapQuotationToSalesOrderHandler(
    IQuotationService quotationService,
    ISalesOrderService salesOrderService,
    ILogger<ConvertSapQuotationToSalesOrderHandler> logger
) : IRequestHandler<ConvertSapQuotationToSalesOrderCommand, ErrorOr<SalesOrderDto>>
{
    public async Task<ErrorOr<SalesOrderDto>> Handle(
        ConvertSapQuotationToSalesOrderCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            var salesOrder = await quotationService.ConvertSapQuotationToSalesOrderAsync(command.DocEntry, command.UserId, cancellationToken);
            if (salesOrder == null)
                return Errors.Quotation.ConversionFailed($"SAP quotation {command.DocEntry} could not be converted to a sales order");

            return await ConvertedQuotationPosting.PostAsync(salesOrderService, salesOrder, command.UserId, logger);
        }
        catch (InvalidOperationException ex)
        {
            return Errors.Quotation.InvalidOperation(ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error converting SAP quotation {DocEntry} to sales order", command.DocEntry);
            return Errors.Quotation.ConversionFailed(ex.Message);
        }
    }
}
