using System.Diagnostics;
using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;

/// <summary>
/// Approves a sales order and queues its post to SAP, answering before SAP does.
/// </summary>
/// <remarks>
/// The post used to run here, in front of the approver: 4 to 22 s an order on 9 Dec 2026, most of it
/// SAP adding the document. <see cref="SalesOrderApprovalPostJob"/> now makes the same post moments
/// later, and <see cref="ApprovedSalesOrderPoster"/> sends what this handler used to send once SAP
/// has the order — or tells the approver why it does not.
/// </remarks>
public sealed class ApproveSalesOrderHandler(
    ISalesOrderService salesOrderService,
    ISalesOrderApprovalPostTrigger postTrigger,
    IAuditService auditService,
    ILogger<ApproveSalesOrderHandler> logger
) : IRequestHandler<ApproveSalesOrderCommand, ErrorOr<SalesOrderDto>>
{
    public async Task<ErrorOr<SalesOrderDto>> Handle(
        ApproveSalesOrderCommand command,
        CancellationToken cancellationToken)
    {
        var approvalTimer = Stopwatch.StartNew();

        try
        {
            var order = await salesOrderService.RequestApprovalAsync(command.Id, command.UserId, cancellationToken);
            approvalTimer.Stop();

            if (order.IsPostingToSap)
            {
                // The request is committed. Waking the job is a courtesy: its own trigger finds the
                // order within half a minute if this does not reach it.
                await postTrigger.TriggerAsync(CancellationToken.None);
            }

            logger.LogInformation(
                "Sales order approval recorded for order {OrderId} ({OrderNumber}) in {ApprovalDurationMs} ms. PostingToSap={PostingToSap}, SAPDocNum={SAPDocNum}",
                command.Id,
                order.OrderNumber,
                approvalTimer.ElapsedMilliseconds,
                order.IsPostingToSap,
                order.SAPDocNum);

            try
            {
                var auditMessage = order.IsPostingToSap
                    ? $"Sales order {command.Id} approved; queued for posting to SAP"
                    : order.IsSynced && order.SAPDocNum.HasValue
                        ? $"Sales order {command.Id} is already in SAP as Doc #{order.SAPDocNum}"
                        : $"Sales order {command.Id} approved";
                await auditService.LogAsync(AuditActions.ApproveSalesOrder, "SalesOrder", command.Id.ToString(), auditMessage, true);
            }
            catch
            {
            }

            return order;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            approvalTimer.Stop();
            logger.LogInformation(
                "Approval request for sales order {OrderId} was canceled by the caller after {ApprovalDurationMs} ms.",
                command.Id,
                approvalTimer.ElapsedMilliseconds);
            throw;
        }
        catch (InvalidOperationException ex)
        {
            approvalTimer.Stop();
            logger.LogWarning(
                ex,
                "Failed to approve sales order {OrderId} for user {UserId} after {ApprovalDurationMs} ms",
                command.Id,
                command.UserId,
                approvalTimer.ElapsedMilliseconds);
            return Errors.SalesOrder.InvalidOperation(ex.Message);
        }
        catch (Exception ex)
        {
            approvalTimer.Stop();
            logger.LogError(
                ex,
                "Unexpected error approving sales order {OrderId} for user {UserId} after {ApprovalDurationMs} ms",
                command.Id,
                command.UserId,
                approvalTimer.ElapsedMilliseconds);

            SalesOrderDto? order = null;
            try
            {
                order = await salesOrderService.GetByIdFromLocalAsync(command.Id, CancellationToken.None);
            }
            catch (Exception lookupEx)
            {
                logger.LogWarning(lookupEx, "Failed to load sales order {OrderId} context for approval error formatting", command.Id);
            }

            return Errors.SalesOrder.ApprovalFailed(
                SalesOrderApprovalFailureMessage.Build(ex.GetBaseException().Message, order?.CardName, order?.CardCode));
        }
    }
}
