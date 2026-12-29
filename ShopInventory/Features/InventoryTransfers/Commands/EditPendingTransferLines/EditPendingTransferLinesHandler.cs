using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Validation;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.InventoryTransfers.Commands.EditPendingTransferLines;

public sealed class EditPendingTransferLinesHandler(
    ApplicationDbContext context,
    ITransferWarehouseAuthorizer warehouseAuthorizer,
    IInventoryTransferApprovalService approvalService,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    ILogger<EditPendingTransferLinesHandler> logger)
    : IRequestHandler<EditPendingTransferLinesCommand, ErrorOr<PendingInventoryTransferDecisionResponseDto>>
{
    public async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> Handle(
        EditPendingTransferLinesCommand command,
        CancellationToken cancellationToken)
    {
        var pending = await context.PendingInventoryTransfers
            .AsTracking()
            .FirstOrDefaultAsync(item => item.Id == command.PendingTransferId, cancellationToken);
        if (pending is null)
            return Errors.InventoryTransfer.PendingTransferNotFound(command.PendingTransferId);

        if (pending.Status is not (PendingInventoryTransferStatuses.AwaitingApproval
            or PendingInventoryTransferStatuses.Approved or PendingInventoryTransferStatuses.PostFailed))
        {
            return Errors.InventoryTransfer.LineEditNotAllowed(pending.Status);
        }

        if (!PendingInventoryTransferMapper.IsLinesVersion(pending, command.LinesVersion))
            return Errors.InventoryTransfer.LinesChangedSinceOpened;

        var waiting = pending.Status == PendingInventoryTransferStatuses.AwaitingApproval;

        // A post whose answer was lost may already be in SAP. Changing the lines and posting again
        // would put a second, different document beside it, so SAP has to be checked first.
        if (pending.Status == PendingInventoryTransferStatuses.PostFailed
            && PendingTransferFailureClassifier.Classify(pending.LastError).Kind == PendingTransferFailureKinds.OutcomeUnknown)
        {
            return Errors.InventoryTransfer.PostOutcomeUnknown;
        }

        // Whoever raised a transfer may correct it while it waits, as they may withdraw it, even when it
        // draws on a warehouse they do not run. Everyone else is held to the source warehouse.
        var raisedIt = pending.CreatedByUserId == command.UserId;
        var mayAskForMore = true;
        if (waiting)
        {
            var editor = await context.Users.AsNoTracking()
                .FirstOrDefaultAsync(user => user.Id == command.UserId && user.IsActive, cancellationToken);
            if (editor is null)
                return Errors.InventoryTransfer.ApproverNotAuthenticated;

            mayAskForMore = PendingTransferLineEditRules.MayAskForMoreWhileWaiting(pending, editor);
        }

        if (!(waiting && raisedIt))
        {
            var scopeCheck = await warehouseAuthorizer.EnsureCanActOnSourceAsync(
                command.UserId, pending.FromWarehouse, cancellationToken);
            if (scopeCheck.IsError)
                return scopeCheck.Errors;
        }

        CreateInventoryTransferRequest payload;
        try
        {
            payload = PendingInventoryTransferMapper.DeserializePayload(pending);
        }
        catch (InvalidOperationException exception)
        {
            return Errors.InventoryTransfer.ValidationFailed(exception.Message);
        }

        var added = command.AddedLines ?? [];
        // An added line sent without a unit takes the product's, so a fractional quantity is measured
        // against the unit SAP will post it in.
        var uomLookup = await UomQuantityValidation.ResolveUomLookupAsync(
            context, added.Select(line => ((string?)line.ItemCode, line.UoMCode)), cancellationToken);

        var edited = ApplyEdits(payload, command.Lines, added, uomLookup);
        if (edited.IsError)
            return edited.Errors;

        var (lines, changes, needsApproval) = edited.Value;
        var editedPayload = PendingInventoryTransferMapper.SerializePayload(
            PendingInventoryTransferMapper.WithLines(payload, lines));

        if (waiting)
        {
            // Taking out a warehouse's only line leaves the approval asking that warehouse about stock it
            // no longer gives or gets, so the stages have to be aimed again, as they are for more stock.
            needsApproval |= ChangesWarehouses(pending, editedPayload);
            if (needsApproval && !mayAskForMore)
                return Errors.InventoryTransfer.LineIncreaseNotAllowed;
        }

        // A post in flight leaves the record reading Approved or PostFailed until SAP answers, and
        // reads this payload when it starts. Taking the poster's own claim stops the lines changing
        // under a post, and a post completing after the record was read being edited afterwards. A
        // decision being recorded holds the same claim, so an approval cannot land on changing lines.
        var acquired = await idempotencyRequestStore.TryAcquireAsync<InventoryTransferDto>(
            PendingInventoryTransferPoster.IdempotencyScope,
            pending.Id.ToString(),
            new { PendingTransferId = pending.Id },
            cancellationToken);
        switch (acquired.Outcome)
        {
            case IdempotencyAcquireOutcome.InProgress:
                return waiting ? Errors.InventoryTransfer.PendingTransferBusy : Errors.InventoryTransfer.PostInProgress;
            case IdempotencyAcquireOutcome.ReplayAvailable:
                return Errors.InventoryTransfer.LineEditNotAllowed(PendingInventoryTransferStatuses.Posted);
            case IdempotencyAcquireOutcome.RequestMismatch:
                return Errors.Idempotency.RequestMismatch("inventory transfer line edit");
        }

        try
        {
            // The record was read before the claim was held. A decision or another edit may have finished
            // in between, and this change was worked out from the lines and status as they were then.
            var asItStands = await context.PendingInventoryTransfers.AsNoTracking()
                .Where(item => item.Id == pending.Id)
                .Select(item => new { item.Status, item.PayloadJson })
                .FirstOrDefaultAsync(cancellationToken);
            if (asItStands?.Status != pending.Status || asItStands.PayloadJson != pending.PayloadJson)
                return Errors.InventoryTransfer.PendingTransferBusy;

            pending.PayloadJson = editedPayload;
            pending.LineCount = lines.Count;
            pending.TotalQuantity = lines.Sum(line => line.Quantity);
            // The failure was against the lines as they were. Left in place it would go on saying the
            // transfer is short after the short line was fixed, so it reads as approved and unposted —
            // which is what it is — until the next post says otherwise.
            pending.LastError = null;

            // Lowering a line or taking one out keeps within what was approved, which is how a
            // transfer short at the depot gets posted. Asking for more of an item, or for an item
            // nobody approved, is a different transfer, and goes back to the approvers; the person
            // who made the change cannot be the one to approve it.
            if (needsApproval)
            {
                pending.Status = PendingInventoryTransferStatuses.AwaitingApproval;
                pending.DecidedAtUtc = null;
                // Not saved first: the approval service works on this same context, so the new lines and
                // the cleared approvals are written together. Saved apart, a failure between the two
                // would leave approvals standing against lines nobody approved.
                var reopened = await approvalService.ReopenAsync(
                    ApprovalDocumentContext.ForPendingTransfer(pending), command.UserId, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);

                // An administrator's change is approved as they make it, so the transfer stays ready
                // to post rather than waiting on a decision nobody else needs to give.
                if (reopened.Status == ApprovalRequestStatuses.Approved)
                {
                    needsApproval = false;
                    pending.Status = PendingInventoryTransferStatuses.Approved;
                    pending.DecidedAtUtc = DateTime.UtcNow;
                    await context.SaveChangesAsync(cancellationToken);
                }
            }
            else
            {
                if (!waiting)
                    pending.Status = PendingInventoryTransferStatuses.Approved;
                await context.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            if (acquired.RequestId is { } requestId)
            {
                try { await idempotencyRequestStore.ReleaseAsync(requestId, CancellationToken.None); }
                catch (Exception exception)
                {
                    logger.LogWarning(exception,
                        "Failed to release the post claim after editing pending inventory transfer {PendingId}", pending.Id);
                }
            }
        }

        var summary = string.Join("; ", changes);
        var reason = string.IsNullOrWhiteSpace(command.Reason) ? null : command.Reason.Trim();

        logger.LogInformation(
            "Lines of {State} inventory transfer {PendingId} from {FromWarehouse} to {ToWarehouse} changed before posting: {Changes}",
            waiting ? "waiting" : "approved", pending.Id, pending.FromWarehouse, pending.ToWarehouse, summary);

        try
        {
            await auditService.LogAsync(
                AuditActions.EditPendingTransferLines, "PendingInventoryTransfer", pending.Id.ToString(),
                $"Changed {(waiting ? "waiting" : "approved")} transfer {pending.DraftNumber ?? pending.Id.ToString()} from {pending.FromWarehouse} " +
                $"to {pending.ToWarehouse} before posting: {summary}" + (reason is null ? "" : $". Reason: {reason}") +
                (needsApproval ? waiting ? ". Approvers asked again." : ". Sent back for approval." : ""),
                true);
        }
        catch { }

        return new PendingInventoryTransferDecisionResponseDto
        {
            PendingTransferId = pending.Id,
            Status = pending.Status,
            ApprovalProcessComplete = pending.Status == PendingInventoryTransferStatuses.Approved,
            Message = (waiting, needsApproval) switch
            {
                (true, true) =>
                    $"Saved {summary}. The approvers have been asked again, and any approval already given has to be given again.",
                (true, false) when pending.Status == PendingInventoryTransferStatuses.AwaitingApproval =>
                    $"Saved {summary}. The transfer is still waiting for approval.",
                (false, true) =>
                    $"Saved {summary}. More stock than was approved needs approving again, so the transfer is back " +
                    "awaiting approval, and someone other than you has to approve it.",
                _ => $"Saved {summary}. Post it to SAP when ready."
            }
        };
    }

    /// <summary>Whether the edited lines draw on, or deliver to, a different set of warehouses.</summary>
    private static bool ChangesWarehouses(PendingInventoryTransferEntity pending, string editedPayload)
    {
        var before = ApprovalDocumentContext.ForPendingTransfer(pending);
        var after = ApprovalDocumentContext.ForPendingTransfer(new PendingInventoryTransferEntity
        {
            Id = pending.Id,
            FromWarehouse = pending.FromWarehouse,
            ToWarehouse = pending.ToWarehouse,
            PayloadJson = editedPayload
        });
        return !SameCodes(before.SourceWarehouses, after.SourceWarehouses) ||
               !SameCodes(before.DestinationWarehouses, after.DestinationWarehouses);
    }

    private static bool SameCodes(IReadOnlyList<string> one, IReadOnlyList<string> other)
        => one.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other);

    /// <summary>
    /// The transfer's lines with <paramref name="edits"/> applied and <paramref name="added"/> put on
    /// the end, a line of text per change, and whether the change asks for more than was approved: a
    /// line raised or an item added.
    /// </summary>
    internal static ErrorOr<(List<CreateInventoryTransferLineRequest> Lines, List<string> Changes, bool NeedsApproval)> ApplyEdits(
        CreateInventoryTransferRequest payload,
        IReadOnlyList<EditPendingTransferLineDto> edits,
        IReadOnlyList<AddPendingTransferLineDto>? added = null,
        IReadOnlyDictionary<string, string>? uomLookup = null)
    {
        var current = payload.Lines!;
        var problems = new List<string>();

        var wanted = new Dictionary<int, decimal>();
        foreach (var edit in edits)
        {
            if (edit.LineNum < 0 || edit.LineNum >= current.Count)
                problems.Add($"Line {edit.LineNum + 1} is not on this transfer.");
            else if (!wanted.TryAdd(edit.LineNum, edit.Quantity))
                problems.Add($"Line {edit.LineNum + 1} is named twice.");
        }

        var kept = new List<CreateInventoryTransferLineRequest>();
        var changes = new List<string>();
        var needsApproval = false;
        for (var index = 0; index < current.Count; index++)
        {
            var line = current[index];
            if (!wanted.TryGetValue(index, out var quantity) || quantity == line.Quantity)
            {
                kept.Add(line);
                continue;
            }

            var label = $"Line {index + 1} ({line.ItemCode})";
            if (quantity < 0)
            {
                problems.Add($"{label}: a quantity cannot be negative; use 0 to take the line out.");
                continue;
            }

            if (quantity == 0)
            {
                changes.Add($"{line.ItemCode} {Format(line.Quantity)} → taken out");
                continue;
            }

            var fractional = UomQuantityValidation.BuildFractionalQuantityValidationError(
                index + 1, line.ItemCode, quantity, line.UoMCode);
            if (fractional is not null)
            {
                problems.Add(fractional);
                continue;
            }

            if (line.SerialNumbers is { Count: > 0 })
            {
                // Which serials stay behind, or which join, cannot be chosen here, and SAP needs one
                // per unit.
                problems.Add($"{label} carries serial numbers, so it can only be taken out or left whole.");
                continue;
            }

            kept.Add(WithQuantity(line, quantity));
            needsApproval |= quantity > line.Quantity;
            changes.Add(quantity > line.Quantity && line.BatchNumbers is { Count: > 0 }
                ? $"{line.ItemCode} {Format(line.Quantity)} → {Format(quantity)} (batches picked again at post)"
                : $"{line.ItemCode} {Format(line.Quantity)} → {Format(quantity)}");
        }

        // An item already on a line that stays is changed on that line. A second line for it would
        // ask the depot for the same stock twice and read as two requests on the printed transfer.
        var onTransfer = new HashSet<string>(
            kept.Select(line => line.ItemCode?.Trim() ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        var addedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < (added?.Count ?? 0); index++)
        {
            var addition = added![index];
            var itemCode = addition.ItemCode?.Trim();
            var lineNumber = current.Count + index + 1;
            if (string.IsNullOrEmpty(itemCode))
            {
                problems.Add($"Line {lineNumber} needs an item code.");
                continue;
            }

            if (onTransfer.Contains(itemCode))
            {
                problems.Add($"{itemCode} is already on this transfer; change that line's quantity instead.");
                continue;
            }

            if (!addedCodes.Add(itemCode))
            {
                problems.Add($"{itemCode} is added twice.");
                continue;
            }

            if (addition.Quantity <= 0)
            {
                problems.Add($"Line {lineNumber} ({itemCode}) needs a quantity above zero.");
                continue;
            }

            var uomCode = UomQuantityValidation.ResolveLineUomCode(
                addition.UoMCode, itemCode, uomLookup ?? new Dictionary<string, string>());
            var fractional = UomQuantityValidation.BuildFractionalQuantityValidationError(
                lineNumber, itemCode, addition.Quantity, uomCode);
            if (fractional is not null)
            {
                problems.Add(fractional);
                continue;
            }

            // No warehouse on the line: it takes the transfer's own, as the lines it was raised with
            // do. No batch either: the post picks batches for a line that arrives without any.
            kept.Add(new CreateInventoryTransferLineRequest
            {
                ItemCode = itemCode,
                Quantity = addition.Quantity,
                UoMCode = uomCode
            });
            changes.Add($"{itemCode} added at {Format(addition.Quantity)}");
            // An item taken off a line and put back at no more than was approved is still approved.
            needsApproval |= addition.Quantity > ApprovedQuantity(current, itemCode);
        }

        if (problems.Count > 0)
            return Errors.InventoryTransfer.ValidationFailed(string.Join(" ", problems));

        if (changes.Count == 0)
            return Errors.InventoryTransfer.ValidationFailed("No line was changed.");

        if (kept.Count == 0)
            return Errors.InventoryTransfer.ValidationFailed(
                "That takes out every line. Withdraw the transfer instead.");

        return (kept, changes, needsApproval);
    }

    /// <summary>
    /// A copy of the line at a new quantity. Lowered, a batch selection keeps its batches in order
    /// until it covers the new quantity, so the batches chosen first — the ones due out first — still
    /// go. Raised, the selection no longer covers the line and SAP refuses a partial one, so it is
    /// dropped and the post picks batches as it does for a line that arrives without any.
    /// </summary>
    private static CreateInventoryTransferLineRequest WithQuantity(CreateInventoryTransferLineRequest line, decimal quantity)
    {
        List<TransferBatchRequest>? batches = null;
        if (line.BatchNumbers is { Count: > 0 } && quantity <= line.Quantity)
        {
            batches = [];
            var remaining = quantity;
            foreach (var batch in line.BatchNumbers)
            {
                if (remaining <= 0)
                    break;

                var take = Math.Min(batch.Quantity, remaining);
                batches.Add(new TransferBatchRequest { BatchNumber = batch.BatchNumber, Quantity = take });
                remaining -= take;
            }
        }

        return new CreateInventoryTransferLineRequest
        {
            ItemCode = line.ItemCode,
            Quantity = quantity,
            UoMCode = line.UoMCode,
            FromWarehouseCode = line.FromWarehouseCode,
            ToWarehouseCode = line.ToWarehouseCode,
            BatchNumbers = batches,
            SerialNumbers = line.SerialNumbers
        };
    }

    private static decimal ApprovedQuantity(IEnumerable<CreateInventoryTransferLineRequest> approved, string itemCode)
        => approved
            .Where(line => string.Equals(line.ItemCode?.Trim(), itemCode, StringComparison.OrdinalIgnoreCase))
            .Sum(line => line.Quantity);

    private static string Format(decimal quantity) => quantity.ToString("0.####", CultureInfo.InvariantCulture);
}
