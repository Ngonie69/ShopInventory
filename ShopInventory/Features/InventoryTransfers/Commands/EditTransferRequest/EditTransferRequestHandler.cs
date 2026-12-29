using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Mappings;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.InventoryTransfers.Commands.EditTransferRequest;

/// <summary>
/// Changes an SAP transfer request: quantities may be adjusted, lines dropped or added, either
/// warehouse reassigned, and the due date and comments changed.
/// </summary>
/// <remarks>
/// Where the change lands depends on the editor's warehouse scope. Someone who runs the source
/// warehouse is changing their own stock and writes to SAP directly. Anyone scoped to other
/// warehouses is not — their change is held here and only reaches SAP once approved, which is
/// the difference between adjusting your own depot's paperwork and adjusting someone else's.
/// <para>
/// A warehouse the edit <em>names</em> is a separate rule, and a stricter one: a warehouse-scoped
/// editor may only move a request onto warehouses assigned to them, and that is refused outright
/// rather than sent for approval. Approval exists for changes someone else should agree to;
/// putting a warehouse you do not run on a document is not such a change, so there is nothing to
/// review — hence the check runs before the hold-or-apply decision.
/// </para>
/// </remarks>
public sealed class EditTransferRequestHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IInventoryTransferApprovalService approvalService,
    ITransferWarehouseAuthorizer warehouseAuthorizer,
    IAuditService auditService,
    IOptions<SAPSettings> settings,
    ILogger<EditTransferRequestHandler> logger)
    : IRequestHandler<EditTransferRequestCommand, ErrorOr<TransferRequestEditResponseDto>>
{
    public async Task<ErrorOr<TransferRequestEditResponseDto>> Handle(
        EditTransferRequestCommand command,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.Enabled) return Errors.InventoryTransfer.SapDisabled;

        var requestedLines = command.Request.Lines ?? [];
        if (requestedLines.Count == 0)
            return Errors.InventoryTransfer.ValidationFailed("At least one line must be kept.");

        var editor = await context.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == command.UserId && user.IsActive, cancellationToken);
        if (editor is null)
            return Errors.InventoryTransfer.ApproverNotAuthenticated;

        InventoryTransferRequest? document;
        try
        {
            document = await sapClient.GetInventoryTransferRequestByDocEntryAsync(command.DocEntry, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Errors.InventoryTransfer.CreationFailed("Request was canceled by the client");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not read transfer request {DocEntry} from SAP", command.DocEntry);
            return Errors.InventoryTransfer.CreationFailed(exception.Message);
        }

        if (document is null)
            return Errors.InventoryTransfer.TransferRequestNotFound(command.DocEntry);

        if (IsClosed(document.DocumentStatus))
            return Errors.InventoryTransfer.TransferRequestNotEditable;

        var (proposedLines, validationError) = TransferRequestEditMapper.BuildProposedLines(document, requestedLines);
        if (validationError is not null)
            return Errors.InventoryTransfer.ValidationFailed(validationError);

        var (warehouseChange, warehouseError) = TransferRequestEditMapper.BuildWarehouseChange(
            document, command.Request.FromWarehouse, command.Request.ToWarehouse);
        if (warehouseError is not null)
            return Errors.InventoryTransfer.ValidationFailed(warehouseError);

        var (headerChange, headerError) = TransferRequestEditMapper.BuildHeaderChange(
            document, command.Request.DueDate, command.Request.Comments);
        if (headerError is not null)
            return Errors.InventoryTransfer.ValidationFailed(headerError);

        // Refused outright, before hold-or-apply: an editor may only name their own warehouses.
        foreach (var warehouse in warehouseChange.NamedWarehouses)
        {
            var assignmentCheck = await warehouseAuthorizer.EnsureCanAssignWarehouseAsync(
                command.UserId, warehouse, cancellationToken);
            if (assignmentCheck.IsError)
                return assignmentCheck.Errors;
        }

        var originalLines = TransferRequestEditMapper.FromDocument(document);
        if (!warehouseChange.ChangesAnything && !headerChange.ChangesAnything &&
            TransferRequestEditMapper.IsNoOp(originalLines, proposedLines!))
            return Errors.InventoryTransfer.ValidationFailed("The request already reads exactly as submitted.");

        var scopeCheck = await warehouseAuthorizer.EnsureCanActOnSourceAsync(
            command.UserId, document.FromWarehouse, cancellationToken);

        return scopeCheck.IsError
            ? await HoldForApprovalAsync(command, document, editor, originalLines, proposedLines!, warehouseChange, headerChange, cancellationToken)
            : await ApplyDirectlyAsync(command, document, proposedLines!, warehouseChange, headerChange, cancellationToken);
    }

    private async Task<ErrorOr<TransferRequestEditResponseDto>> ApplyDirectlyAsync(
        EditTransferRequestCommand command,
        InventoryTransferRequest document,
        List<TransferRequestEditLineDto> proposedLines,
        TransferRequestEditMapper.WarehouseChange warehouseChange,
        TransferRequestEditMapper.HeaderChange headerChange,
        CancellationToken cancellationToken)
    {
        try
        {
            var updated = await sapClient.UpdateInventoryTransferRequestAsync(
                command.DocEntry,
                TransferRequestEditMapper.ToSapLines(
                    proposedLines,
                    warehouseChange.FromWarehouse ?? document.FromWarehouse,
                    warehouseChange.ToWarehouse ?? document.ToWarehouse),
                warehouseChange.FromWarehouse, warehouseChange.ToWarehouse,
                headerChange.DueDate, headerChange.CommentsFor(document), cancellationToken);

            try
            {
                await auditService.LogAsync(
                    AuditActions.EditTransferRequest, "TransferRequest", command.DocEntry.ToString(),
                    $"Transfer request #{document.DocNum} changed to {proposedLines.Count} line(s)" +
                    DescribeWarehouseChange(document, warehouseChange) + DescribeHeaderChange(headerChange), true);
            }
            catch { }

            return new TransferRequestEditResponseDto
            {
                Message = $"Transfer request #{document.DocNum} updated.",
                RequestDocEntry = command.DocEntry,
                RequiresApproval = false,
                TransferRequest = updated.ToDto()
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Errors.InventoryTransfer.CreationFailed("Request was canceled by the client");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to update transfer request {DocEntry} in SAP", command.DocEntry);
            return Errors.InventoryTransfer.CreationFailed(exception.Message);
        }
    }

    private async Task<ErrorOr<TransferRequestEditResponseDto>> HoldForApprovalAsync(
        EditTransferRequestCommand command,
        InventoryTransferRequest document,
        User editor,
        List<TransferRequestEditLineDto> originalLines,
        List<TransferRequestEditLineDto> proposedLines,
        TransferRequestEditMapper.WarehouseChange warehouseChange,
        TransferRequestEditMapper.HeaderChange headerChange,
        CancellationToken cancellationToken)
    {
        // One held change at a time per request: a second proposal would be reviewed against
        // lines the first one is already about to move.
        var alreadyHeld = await context.PendingTransferRequestEdits.AsNoTracking().AnyAsync(
            item => item.RequestDocEntry == command.DocEntry &&
                    item.Status == PendingTransferRequestEditStatuses.AwaitingApproval,
            cancellationToken);
        if (alreadyHeld)
            return Errors.InventoryTransfer.TransferRequestEditInFlight(command.DocEntry);

        var edit = new PendingTransferRequestEditEntity
        {
            RequestDocEntry = document.DocEntry,
            RequestDocNum = document.DocNum,
            FromWarehouse = document.FromWarehouse?.Trim() ?? string.Empty,
            ToWarehouse = document.ToWarehouse?.Trim() ?? string.Empty,
            ProposedFromWarehouse = warehouseChange.FromWarehouse,
            ProposedToWarehouse = warehouseChange.ToWarehouse,
            ProposedDueDate = headerChange.DueDate,
            ProposedComments = headerChange.CommentText,
            OriginalLinesJson = TransferRequestEditMapper.Serialize(originalLines),
            ProposedLinesJson = TransferRequestEditMapper.Serialize(proposedLines),
            Status = PendingTransferRequestEditStatuses.AwaitingApproval,
            CreatedByUserId = editor.Id,
            CreatedByName = BuildDisplayName(editor),
            CreatedByRole = editor.Role,
            Reason = Truncate(command.Request.Reason, 500)
        };

        context.PendingTransferRequestEdits.Add(edit);
        await context.SaveChangesAsync(cancellationToken);

        try
        {
            var approvalRequest = await approvalService.EnsureRequestAsync(
                ApprovalDocumentContext.ForRequestEdit(edit), editor.Id, cancellationToken);
            edit.ApprovalRequestId = approvalRequest.Id;
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            // Without an approval request the change could never be actioned, so do not keep it.
            logger.LogError(exception, "Could not open an approval request for transfer request change {EditId}", edit.Id);
            context.PendingTransferRequestEdits.Remove(edit);
            await context.SaveChangesAsync(CancellationToken.None);
            return Errors.InventoryTransfer.InvalidOperation(exception.Message);
        }

        try
        {
            await auditService.LogAsync(
                AuditActions.SubmitTransferRequestEditForApproval, "TransferRequestEdit", edit.Id.ToString(),
                $"Change to transfer request #{document.DocNum} ({document.FromWarehouse} → {document.ToWarehouse}) " +
                $"submitted for approval{DescribeWarehouseChange(document, warehouseChange)}{DescribeHeaderChange(headerChange)}", true);
        }
        catch { }

        // The caller has just proposed it, so it is theirs to withdraw, and not theirs to decide.
        var held = TransferRequestEditMapper.ToDto(edit);
        held.CanCurrentUserWithdraw = true;

        return new TransferRequestEditResponseDto
        {
            Message = $"You are not assigned to warehouse {document.FromWarehouse}, so this change was sent for approval. " +
                      "It will be applied to the transfer request once approved.",
            RequestDocEntry = command.DocEntry,
            RequiresApproval = true,
            PendingEdit = held
        };
    }

    /// <summary>Audit trail suffix naming the move, or nothing when no warehouse changed.</summary>
    private static string DescribeWarehouseChange(
        InventoryTransferRequest document,
        TransferRequestEditMapper.WarehouseChange change)
    {
        if (!change.ChangesAnything) return string.Empty;

        var from = change.FromWarehouse ?? document.FromWarehouse;
        var to = change.ToWarehouse ?? document.ToWarehouse;
        return $", reassigned from {document.FromWarehouse} → {document.ToWarehouse} to {from} → {to}";
    }

    /// <summary>Audit trail suffix for the due date and comments, or nothing when neither changed.</summary>
    private static string DescribeHeaderChange(TransferRequestEditMapper.HeaderChange change) =>
        (change.DueDate is { } dueDate ? $", due {TransferRequestEditMapper.FormatDate(dueDate)}" : string.Empty) +
        (change.CommentText switch
        {
            null => string.Empty,
            "" => ", comments cleared",
            var text => $", comments now \"{text}\""
        });

    private static bool IsClosed(string? documentStatus) =>
        string.Equals(documentStatus, "bost_Close", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(documentStatus, "Closed", StringComparison.OrdinalIgnoreCase);

    private static string BuildDisplayName(User user)
    {
        var name = string.Join(' ', new[] { user.FirstName, user.LastName }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.IsNullOrWhiteSpace(name) ? user.Username : name;
    }

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null :
        value.Length <= maxLength ? value.Trim() : value.Trim()[..maxLength];
}
