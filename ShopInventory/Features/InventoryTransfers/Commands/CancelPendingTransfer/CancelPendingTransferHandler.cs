using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.InventoryTransfers.Commands.CancelPendingTransfer;

public sealed class CancelPendingTransferHandler(
    ApplicationDbContext context,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    ILogger<CancelPendingTransferHandler> logger)
    : IRequestHandler<CancelPendingTransferCommand, ErrorOr<PendingInventoryTransferDecisionResponseDto>>
{
    public async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> Handle(
        CancelPendingTransferCommand command,
        CancellationToken cancellationToken)
    {
        var pending = await context.PendingInventoryTransfers
            .AsTracking()
            .FirstOrDefaultAsync(item => item.Id == command.PendingTransferId, cancellationToken);
        if (pending is null)
            return Errors.InventoryTransfer.PendingTransferNotFound(command.PendingTransferId);

        if (pending.Status != PendingInventoryTransferStatuses.AwaitingApproval)
            return Errors.InventoryTransfer.PendingTransferNotActionable(pending.Status);

        var user = await context.Users.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == command.UserId && item.IsActive, cancellationToken);
        if (user is null)
            return Errors.InventoryTransfer.ApproverNotAuthenticated;

        if (!PendingTransferLineEditRules.MayWithdraw(pending, user))
            return Error.Forbidden(
                "InventoryTransfer.CancelNotAllowed",
                "Only the person who submitted this transfer, or an administrator, can withdraw it.");

        // The claim a decision, a line change and a post all take. Without it a withdrawal could land
        // while the last approval was posting, and the transfer would read Cancelled with a SAP
        // document behind it.
        var acquired = await idempotencyRequestStore.TryAcquireAsync<InventoryTransferDto>(
            PendingInventoryTransferPoster.IdempotencyScope,
            pending.Id.ToString(),
            new { PendingTransferId = pending.Id },
            cancellationToken);
        switch (acquired.Outcome)
        {
            case IdempotencyAcquireOutcome.InProgress:
                return Errors.InventoryTransfer.PendingTransferBusy;
            case IdempotencyAcquireOutcome.ReplayAvailable:
                return Errors.InventoryTransfer.PendingTransferNotActionable(PendingInventoryTransferStatuses.Posted);
            case IdempotencyAcquireOutcome.RequestMismatch:
                return Errors.Idempotency.RequestMismatch("inventory transfer withdrawal");
        }

        try
        {
            // Read before the claim was held, so it may have been decided in between.
            await context.Entry(pending).ReloadAsync(cancellationToken);
            if (pending.Status != PendingInventoryTransferStatuses.AwaitingApproval)
                return Errors.InventoryTransfer.PendingTransferNotActionable(pending.Status);

            pending.Status = PendingInventoryTransferStatuses.Cancelled;
            pending.DecidedAtUtc = DateTime.UtcNow;

            if (pending.ApprovalRequestId is { } approvalRequestId)
            {
                var approvalRequest = await context.ApprovalRequests
                    .AsTracking()
                    .FirstOrDefaultAsync(item => item.Id == approvalRequestId, cancellationToken);
                if (approvalRequest is not null)
                {
                    approvalRequest.Status = ApprovalRequestStatuses.Cancelled;
                    approvalRequest.CompletedAtUtc ??= DateTime.UtcNow;
                }
            }

            await context.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            if (acquired.RequestId is { } requestId)
            {
                try { await idempotencyRequestStore.ReleaseAsync(requestId, CancellationToken.None); }
                catch (Exception exception)
                {
                    logger.LogWarning(exception,
                        "Failed to release the post claim after withdrawing pending inventory transfer {PendingId}", pending.Id);
                }
            }
        }

        try
        {
            await auditService.LogAsync(
                AuditActions.CancelPendingTransfer, "PendingInventoryTransfer", pending.Id.ToString(),
                $"Withdrew transfer from {pending.FromWarehouse} to {pending.ToWarehouse}", true);
        }
        catch { }

        return new PendingInventoryTransferDecisionResponseDto
        {
            PendingTransferId = pending.Id,
            Status = pending.Status,
            Decision = ApprovalRequestStatuses.Cancelled,
            Message = "The inventory transfer was withdrawn and will not be posted to SAP."
        };
    }
}
