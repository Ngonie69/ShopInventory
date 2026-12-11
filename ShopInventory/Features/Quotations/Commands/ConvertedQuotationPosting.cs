using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.Quotations.Commands;

/// <summary>
/// Posts the sales order a quotation was converted to, the way a sales order raised in the Web is
/// posted as it is saved. The quotation was already agreed with the customer, so leaving its order as
/// a draft for someone to find and approve only delayed it.
/// </summary>
/// <remarks>
/// The conversion is committed before this runs. A refusal from SAP (credit hold, a UoM it cannot
/// resolve) leaves the order a draft with the reason in <see cref="SalesOrderDto.SyncError"/>, where
/// the sales order page already shows it and offers approval again, rather than failing a conversion
/// that has happened. The post is not cancellable for the same reason: a caller who leaves mid-post
/// must not turn a committed conversion into an error.
/// </remarks>
public static class ConvertedQuotationPosting
{
    public static async Task<SalesOrderDto> PostAsync(
        ISalesOrderService salesOrders,
        SalesOrderDto draft,
        Guid userId,
        ILogger logger)
    {
        try
        {
            return await salesOrders.ApproveAsync(draft.Id, userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Sales order {OrderNumber} converted from a quotation was not posted to SAP and remains a draft",
                draft.OrderNumber);

            draft.SyncError = ex.Message;
            return draft;
        }
    }
}
