using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;

/// <summary>
/// Posts one approved sales order to SAP for <see cref="SalesOrderApprovalPostJob"/> and tells the
/// people concerned what came of it.
/// </summary>
/// <remarks>
/// When SAP takes the order, the notifications are the ones the approve call sent: the rep and the
/// staff roles for a mobile order. When it does not, the approver hears why, since they are no longer
/// on the call that would have told them; the order itself is back at its status with the reason in
/// its sync error, as before.
/// </remarks>
public sealed class ApprovedSalesOrderPoster(
    ISalesOrderService salesOrderService,
    INotificationService notificationService,
    IAuditService auditService,
    ApplicationDbContext context,
    ILogger<ApprovedSalesOrderPoster> logger)
{
    public async Task<SalesOrderApprovalPostOutcome> PostAsync(
        SalesOrderPostRequest request,
        CancellationToken cancellationToken)
    {
        var postTimer = Stopwatch.StartNew();
        var result = await salesOrderService.PostRequestedApprovalAsync(
            request.OrderId,
            request.RequestedAt,
            cancellationToken);
        postTimer.Stop();

        var sinceApproval = DateTime.UtcNow - request.RequestedAt;

        switch (result.Outcome)
        {
            case SalesOrderApprovalPostOutcome.Posted when result.Order is { } posted:
                logger.LogInformation(
                    "Posted approved sales order {OrderId} ({OrderNumber}) to SAP as DocNum {SAPDocNum} in {PostDurationMs} ms, {SinceApprovalMs:F0} ms after it was approved",
                    posted.Id,
                    posted.OrderNumber,
                    posted.SAPDocNum,
                    postTimer.ElapsedMilliseconds,
                    sinceApproval.TotalMilliseconds);

                await NotifyApprovedAsync(posted);
                await AuditAsync(
                    result.ApproverUserId,
                    posted.Id,
                    $"Sales order {posted.Id} posted to SAP as Doc #{posted.SAPDocNum}",
                    success: true,
                    errorMessage: null);
                break;

            case SalesOrderApprovalPostOutcome.Refused:
                var failure = result.Failure ?? new InvalidOperationException("The post to SAP failed.");
                var reason = SalesOrderApprovalFailureMessage.Describe(
                    failure,
                    result.Order?.CardName,
                    result.Order?.CardCode);

                logger.LogWarning(
                    failure,
                    "Approved sales order {OrderId} ({OrderNumber}) was not posted to SAP after {PostDurationMs} ms: {Reason}",
                    request.OrderId,
                    request.OrderNumber,
                    postTimer.ElapsedMilliseconds,
                    reason);

                if (result.Order is { } refused && result.ApproverUserId is { } approverUserId)
                {
                    await NotifyApproverOfRefusalAsync(
                        refused,
                        approverUserId,
                        reason,
                        SalesOrderService.IsUncertainSapPostingFailure(failure));
                }

                await AuditAsync(
                    result.ApproverUserId,
                    request.OrderId,
                    $"Sales order {request.OrderId} was approved but not posted to SAP",
                    success: false,
                    errorMessage: reason);
                break;

            default:
                logger.LogDebug(
                    "Queued approval of sales order {OrderId} ({OrderNumber}) at {RequestedAt:O} was already served",
                    request.OrderId,
                    request.OrderNumber,
                    request.RequestedAt);
                break;
        }

        return result.Outcome;
    }

    private async Task NotifyApprovedAsync(SalesOrderDto order)
    {
        if (order.Source != SalesOrderSource.Mobile)
        {
            return;
        }

        var customerName = string.IsNullOrWhiteSpace(order.CardName) ? order.CardCode : order.CardName;
        var title = $"Sales Order Approved: {order.OrderNumber}";
        var creatorMessage = order.SAPDocNum.HasValue
            ? $"Your mobile sales order {order.OrderNumber} for {customerName} was approved and posted to SAP as document #{order.SAPDocNum}."
            : $"Your mobile sales order {order.OrderNumber} for {customerName} was approved successfully.";
        var staffMessage = order.SAPDocNum.HasValue
            ? $"Mobile sales order {order.OrderNumber} for {customerName} was approved and posted to SAP as document #{order.SAPDocNum}."
            : $"Mobile sales order {order.OrderNumber} for {customerName} was approved successfully.";
        var data = new Dictionary<string, string>
        {
            ["sapDocNum"] = order.SAPDocNum?.ToString() ?? string.Empty,
            ["action"] = "Approved"
        };

        var creatorNotification = SalesOrderLifecycleNotificationFactory.CreateCreatorNotification(
            order, title, creatorMessage, "Success", data);
        if (creatorNotification is not null)
        {
            try
            {
                await notificationService.CreateNotificationAsync(creatorNotification, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to notify creator {Username} about approved mobile sales order {OrderId}",
                    order.CreatedByUserName,
                    order.Id);
            }
        }

        try
        {
            foreach (var staffNotification in SalesOrderLifecycleNotificationFactory.CreateStaffNotifications(
                         order, title, staffMessage, "Success", data))
            {
                await notificationService.CreateNotificationAsync(staffNotification, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish staff approval notifications for mobile sales order {OrderId}", order.Id);
        }
    }

    /// <param name="uncertain">
    /// SAP could not be asked whether it took the order, so it may be there: the approver is told that
    /// rather than that it did not go in, and how approving again checks SAP before posting.
    /// </param>
    private async Task NotifyApproverOfRefusalAsync(SalesOrderDto order, Guid approverUserId, string reason, bool uncertain)
    {
        try
        {
            var approver = await FindUserAsync(approverUserId);
            var customerName = string.IsNullOrWhiteSpace(order.CardName) ? order.CardCode : order.CardName;
            var holdMinutes = (int)SalesOrderService.UncertainSapPostingRetryHold.TotalMinutes;
            var notification = uncertain
                ? SalesOrderLifecycleNotificationFactory.CreateApproverNotification(
                    order,
                    approverUserId,
                    approver?.Username,
                    $"Sales Order Not Confirmed in SAP: {order.OrderNumber}",
                    $"SAP did not confirm whether it took sales order {order.OrderNumber} for {customerName}. Approving it again after {holdMinutes} minutes looks for it in SAP first and posts it only if SAP does not have it.",
                    "Warning",
                    new Dictionary<string, string> { ["action"] = "PostUnconfirmed" })
                : SalesOrderLifecycleNotificationFactory.CreateApproverNotification(
                    order,
                    approverUserId,
                    approver?.Username,
                    $"Sales Order Not Posted: {order.OrderNumber}",
                    $"Sales order {order.OrderNumber} for {customerName} did not go into SAP, so it is still waiting for approval. {reason}",
                    "Error",
                    new Dictionary<string, string> { ["action"] = "PostRefused" });

            await notificationService.CreateNotificationAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to tell user {UserId} that sales order {OrderId} was not posted to SAP",
                approverUserId,
                order.Id);
        }
    }

    private async Task AuditAsync(Guid? approverUserId, int orderId, string details, bool success, string? errorMessage)
    {
        try
        {
            var approver = approverUserId is { } id ? await FindUserAsync(id) : null;
            await auditService.LogAsync(
                AuditActions.ApproveSalesOrder,
                approver?.Username ?? "system",
                approver?.Role ?? "System",
                "SalesOrder",
                orderId.ToString(),
                details,
                endpoint: null,
                isSuccess: success,
                errorMessage: errorMessage);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to audit the SAP post of sales order {OrderId}", orderId);
        }
    }

    private Task<ApproverIdentity?> FindUserAsync(Guid userId) =>
        context.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new ApproverIdentity(user.Username, user.Role))
            .FirstOrDefaultAsync(CancellationToken.None);

    private sealed record ApproverIdentity(string Username, string Role);
}
