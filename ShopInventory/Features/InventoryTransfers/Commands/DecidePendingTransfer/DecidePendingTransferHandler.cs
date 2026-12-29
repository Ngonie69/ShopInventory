using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.InventoryTransfers.Commands.DecidePendingTransfer;

public sealed class DecidePendingTransferHandler(
    ApplicationDbContext context,
    IInventoryTransferApprovalService approvalService,
    ITransferWarehouseAuthorizer warehouseAuthorizer,
    IPendingInventoryTransferPoster poster,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    IOptions<SAPSettings> settings,
    ILogger<DecidePendingTransferHandler> logger)
    : IRequestHandler<DecidePendingTransferCommand, ErrorOr<PendingInventoryTransferDecisionResponseDto>>
{
    /// <summary>
    /// How long a decision may hold the transfer while it is recorded. That is a few database writes; the
    /// limit only matters if the process dies partway, when it frees the transfer for the next attempt.
    /// </summary>
    private static readonly TimeSpan RecordingLease = TimeSpan.FromMinutes(2);

    public async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> Handle(
        DecidePendingTransferCommand command,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.Enabled) return Errors.InventoryTransfer.SapDisabled;

        var approving = string.Equals(command.Decision, ApprovalDecisionValues.Approved, StringComparison.OrdinalIgnoreCase);
        var rejecting = string.Equals(command.Decision, ApprovalDecisionValues.NotApproved, StringComparison.OrdinalIgnoreCase);
        if (!approving && !rejecting)
            return Errors.InventoryTransfer.ValidationFailed("Decision must be Approved or NotApproved.");

        // Tracked: the decision moves this record to Approved and the post moves it to Posted.
        var pending = await context.PendingInventoryTransfers
            .AsTracking()
            .FirstOrDefaultAsync(item => item.Id == command.PendingTransferId, cancellationToken);
        if (pending is null)
            return Errors.InventoryTransfer.PendingTransferNotFound(command.PendingTransferId);

        if (pending.Status != PendingInventoryTransferStatuses.AwaitingApproval)
            return Errors.InventoryTransfer.PendingTransferNotActionable(pending.Status);

        // Either end of the transfer, not just the source: a stage aimed at the receiving warehouse
        // asks the shop's stock user to accept stock leaving Dispatch.
        var document = ApprovalDocumentContext.ForPendingTransfer(pending);
        var scopeCheck = await warehouseAuthorizer.EnsureCanDecideAsync(
            command.UserId, document.SourceWarehouses, document.DestinationWarehouses, cancellationToken);
        if (scopeCheck.IsError)
            return scopeCheck.Errors;

        // A change that asks for more clears the decisions and asks everyone again, so the same person
        // approving the same stage is a new decision rather than a repeat of their first.
        var round = await context.ApprovalRequests.AsNoTracking()
            .Where(item => item.DocumentType == document.DocumentType && item.DocumentKey == document.DocumentKey)
            .Select(item => item.ReopenedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        long? idempotencyRequestId = null;
        long? recordingClaimId = null;
        var release = false;
        try
        {
            var key = $"{pending.Id}:{command.StageId?.ToString() ?? "auto"}:{command.UserId}:{command.Decision}";
            if (round is { } reopenedAt)
                key += $":{reopenedAt.Ticks}";
            var acquired = await idempotencyRequestStore.TryAcquireAsync<PendingInventoryTransferDecisionResponseDto>(
                "pending-inventory-transfer-decision", key,
                new { command.PendingTransferId, command.StageId, command.UserId, command.Decision }, cancellationToken);
            switch (acquired.Outcome)
            {
                case IdempotencyAcquireOutcome.ReplayAvailable when acquired.Response is not null: return acquired.Response;
                case IdempotencyAcquireOutcome.InProgress: return Errors.InventoryTransfer.ApprovalInProgress;
                case IdempotencyAcquireOutcome.RequestMismatch: return Errors.Idempotency.RequestMismatch("inventory transfer approval decision");
                case IdempotencyAcquireOutcome.Acquired: idempotencyRequestId = acquired.RequestId; release = true; break;
            }

            // The claim a post and a line change take, held while the decision is recorded and let go
            // before the post takes it. Without it the lines could change between being checked here and
            // being approved, and the approval would stand on lines nobody read.
            var claim = await idempotencyRequestStore.TryAcquireAsync<InventoryTransferDto>(
                PendingInventoryTransferPoster.IdempotencyScope, pending.Id.ToString(),
                new { PendingTransferId = pending.Id }, RecordingLease, cancellationToken);
            if (claim.Outcome != IdempotencyAcquireOutcome.Acquired)
                return Errors.InventoryTransfer.PendingTransferBusy;
            recordingClaimId = claim.RequestId;

            await context.Entry(pending).ReloadAsync(cancellationToken);
            if (pending.Status != PendingInventoryTransferStatuses.AwaitingApproval)
                return Errors.InventoryTransfer.PendingTransferNotActionable(pending.Status);
            if (!PendingInventoryTransferMapper.IsLinesVersion(pending, command.LinesVersion))
                return Errors.InventoryTransfer.LinesChangedSinceOpened;

            document = ApprovalDocumentContext.ForPendingTransfer(pending);
            var decision = await approvalService.SubmitDecisionAsync(
                document,
                command.UserId,
                approving ? ApprovalDecisionValues.Approved : ApprovalDecisionValues.NotApproved,
                command.StageId,
                command.Remarks,
                cancellationToken);
            if (decision.IsError) return decision.Errors;

            try
            {
                await auditService.LogAsync(
                    approving ? AuditActions.ApproveTransferStage : AuditActions.RejectTransferStage,
                    "PendingInventoryTransfer", pending.Id.ToString(),
                    $"{command.Decision} stage '{decision.Value.StageName}'. Status: {decision.Value.RequestStatus}. Remarks: {command.Remarks}",
                    true);
            }
            catch { }

            var response = new PendingInventoryTransferDecisionResponseDto
            {
                PendingTransferId = pending.Id,
                Decision = approving ? ApprovalDecisionValues.Approved : ApprovalDecisionValues.NotApproved,
                ApprovalProcessComplete = decision.Value.ApprovalProcessComplete,
                Message = decision.Value.Message,
                Status = pending.Status
            };

            if (decision.Value.Rejected)
            {
                pending.Status = PendingInventoryTransferStatuses.Rejected;
                pending.DecidedAtUtc = DateTime.UtcNow;
                await context.SaveChangesAsync(cancellationToken);
                response.Status = pending.Status;
                response.Message = "The inventory transfer was rejected and will not be posted to SAP.";
            }
            else if (decision.Value.ApprovalProcessComplete)
            {
                pending.Status = PendingInventoryTransferStatuses.Approved;
                pending.DecidedAtUtc = DateTime.UtcNow;
                await context.SaveChangesAsync(cancellationToken);

                // The post takes this claim for itself.
                await ReleaseAsync(recordingClaimId);
                recordingClaimId = null;

                var posted = await poster.PostAsync(pending, command.UserId);
                if (posted.IsError)
                {
                    // The approval itself stands; only the SAP post failed, so surface the error
                    // without replaying the decision. The transfer can be posted again later.
                    return posted.Errors;
                }

                response.Transfer = posted.Value;
                response.Status = pending.Status;
                response.Message = $"Approval complete. Inventory transfer #{posted.Value.DocNum} posted to SAP.";
            }

            if (idempotencyRequestId.HasValue)
            {
                await idempotencyRequestStore.CompleteAsync(idempotencyRequestId.Value, response, cancellationToken);
                release = false;
            }

            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Errors.InventoryTransfer.CreationFailed("Request was canceled by the client");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Error recording an approval decision for pending inventory transfer {PendingId}", command.PendingTransferId);
            return Errors.InventoryTransfer.CreationFailed(exception.Message);
        }
        finally
        {
            await ReleaseAsync(recordingClaimId);
            if (release)
                await ReleaseAsync(idempotencyRequestId);
        }
    }

    private async Task ReleaseAsync(long? requestId)
    {
        if (requestId is null) return;
        try { await idempotencyRequestStore.ReleaseAsync(requestId.Value, CancellationToken.None); }
        catch (Exception exception) { logger.LogWarning(exception, "Failed to release the pending transfer decision lock"); }
    }
}
