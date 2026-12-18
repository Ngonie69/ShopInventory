using ErrorOr;
using MediatR;
using ShopInventory.Common.Validation;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.Notifications;
using ShopInventory.Mappings;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace ShopInventory.Features.InventoryTransfers.Commands.CreateTransferRequest;

public sealed class CreateTransferRequestHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    IInventoryTransferApprovalService approvalService,
    INotificationService notificationService,
    IOptions<SAPSettings> settings,
    ILogger<CreateTransferRequestHandler> logger
) : IRequestHandler<CreateTransferRequestCommand, ErrorOr<TransferRequestCreatedResponseDto>>
{
    public Task<ErrorOr<TransferRequestCreatedResponseDto>> Handle(
        CreateTransferRequestCommand command,
        CancellationToken cancellationToken)
        => IdempotentCreate.RunAsync(
            idempotencyRequestStore,
            logger,
            "transferrequests.create",
            "transfer request creation",
            command.Request.ClientRequestId,
            command.Request,
            token => CreateAsync(command, token),
            cancellationToken);

    // Keeps its own commit point (postCommitted below); IdempotentCreate keeps the claim for exactly
    // the errors that say the post may have landed — SapPostUncertain carries the mark.
    private async Task<ErrorOr<TransferRequestCreatedResponseDto>> CreateAsync(
        CreateTransferRequestCommand command,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.Enabled)
            return Errors.InventoryTransfer.SapDisabled;

        var request = command.Request;

        var requestingUser = await context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == command.UserId && user.IsActive, cancellationToken);
        if (requestingUser is null)
            return Errors.InventoryTransfer.ApproverNotAuthenticated;

        request.RequesterName = string.Join(' ', new[] { requestingUser.FirstName, requestingUser.LastName }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(request.RequesterName))
            request.RequesterName = requestingUser.Username;
        request.RequesterEmail = requestingUser.Email;

        // Validate positive quantities
        var quantityErrors = await ValidateTransferRequestQuantitiesAsync(request, cancellationToken);
        if (quantityErrors.Count > 0)
        {
            logger.LogWarning("Transfer request quantity validation failed: {Errors}", string.Join(", ", quantityErrors));
            return Errors.InventoryTransfer.ValidationFailed(
            $"Quantity validation failed: {string.Join("; ", quantityErrors)}");
        }

        // Set once the post is committed, and read by the cancellation filters below. Past that
        // point the request token no longer governs, so an OperationCanceledException can only be
        // the SAP client's own timeout — a different outcome, needing a different message.
        var postCommitted = false;

        try
        {
            // Validate warehouse codes exist in SAP
            try
            {
                using var warehouseValidationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                warehouseValidationCts.CancelAfter(TimeSpan.FromSeconds(15));

                var warehouses = await sapClient.GetWarehousesAsync(warehouseValidationCts.Token);
                var validCodes = new HashSet<string>(warehouses.Select(w => w.WarehouseCode!), StringComparer.OrdinalIgnoreCase);

                var invalidWarehouses = new List<string>();

                if (!string.IsNullOrWhiteSpace(request.FromWarehouse) && !validCodes.Contains(request.FromWarehouse))
                    invalidWarehouses.Add($"FromWarehouse '{request.FromWarehouse}' does not exist in SAP");

                if (!string.IsNullOrWhiteSpace(request.ToWarehouse) && !validCodes.Contains(request.ToWarehouse))
                    invalidWarehouses.Add($"ToWarehouse '{request.ToWarehouse}' does not exist in SAP");

                if (request.Lines != null)
                {
                    for (int i = 0; i < request.Lines.Count; i++)
                    {
                        var line = request.Lines[i];
                        if (!string.IsNullOrWhiteSpace(line.FromWarehouseCode) && !validCodes.Contains(line.FromWarehouseCode))
                            invalidWarehouses.Add($"Line {i + 1}: FromWarehouseCode '{line.FromWarehouseCode}' does not exist in SAP");
                        if (!string.IsNullOrWhiteSpace(line.ToWarehouseCode) && !validCodes.Contains(line.ToWarehouseCode))
                            invalidWarehouses.Add($"Line {i + 1}: ToWarehouseCode '{line.ToWarehouseCode}' does not exist in SAP");
                    }
                }

                if (invalidWarehouses.Count > 0)
                {
                    logger.LogWarning("Invalid warehouse codes in transfer request: {Errors}", string.Join(", ", invalidWarehouses));
                    return Errors.InventoryTransfer.InvalidWarehouse(string.Join("; ", invalidWarehouses));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Warehouse validation timed out after 15s. Proceeding without warehouse validation.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not validate warehouse codes against SAP. Proceeding without warehouse validation.");
            }

            logger.LogInformation("Creating transfer request with {LineCount} lines from {FromWarehouse} to {ToWarehouse}",
                request.Lines?.Count ?? 0, request.FromWarehouse, request.ToWarehouse);

            // The last safe abort. Everything above is preparation and may be cancelled freely;
            // everything below is a durable obligation and runs on CancellationToken.None.
            //
            // The approval row is what makes the document exist for the app: the Service Layer
            // bypasses B1's own approval procedures, so the local engine is the only control over a
            // transfer request. Creating it in SAP on the request token and then recording it on
            // the same token put a disconnect between those two lines — and a disconnect there left
            // SAP holding a transfer request the approval engine had never heard of, with nothing
            // to find it again: EnsureRequestAsync is idempotent but only the create, edit and
            // convert paths ever call it, and there is no reconciliation job for approvals.
            cancellationToken.ThrowIfCancellationRequested();
            postCommitted = true;

            var transferRequest = await sapClient.CreateInventoryTransferRequestAsync(request, CancellationToken.None);
            var approval = await approvalService.EnsureRequestAsync(transferRequest, requestingUser.Id, CancellationToken.None);
            var requiresApproval = approval.Status != ApprovalRequestStatuses.Approved;

            logger.LogInformation("Transfer request created successfully. DocEntry: {DocEntry}, DocNum: {DocNum}, From: {FromWarehouse}, To: {ToWarehouse}",
                transferRequest.DocEntry, transferRequest.DocNum, request.FromWarehouse, request.ToWarehouse);

            try { await auditService.LogAsync(AuditActions.CreateTransferRequest, "TransferRequest", transferRequest.DocEntry.ToString(), $"Transfer request #{transferRequest.DocNum} from {request.FromWarehouse} to {request.ToWarehouse}", true); } catch { }

            var transferRequestDto = transferRequest.ToDto();

            try
            {
                var fromWarehouse = transferRequestDto.FromWarehouse ?? request.FromWarehouse ?? "unspecified";
                var toWarehouse = transferRequestDto.ToWarehouse ?? request.ToWarehouse ?? "unknown";

                await notificationService.CreateNotificationAsync(
                    ModuleNotificationFactory.CreateBroadcastNotification(
                        $"Transfer Request Created: #{transferRequest.DocNum}",
                        $"Transfer request #{transferRequest.DocNum} from {fromWarehouse} to {toWarehouse} was created successfully.",
                        "Success",
                        "TransferRequest",
                        "TransferRequest",
                        transferRequest.DocEntry.ToString(),
                        "/inventory-transfers",
                        new Dictionary<string, string>
                        {
                            ["docEntry"] = transferRequest.DocEntry.ToString(),
                            ["docNum"] = transferRequest.DocNum.ToString(),
                            ["fromWarehouse"] = fromWarehouse,
                            ["toWarehouse"] = toWarehouse,
                            ["status"] = transferRequestDto.DocumentStatus ?? string.Empty
                        }),
                    // Past the commit point: the document exists, so it should announce itself even
                    // if the caller who created it has since gone.
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to publish transfer request notification for DocEntry {DocEntry}", transferRequest.DocEntry);
            }

            return new TransferRequestCreatedResponseDto
            {
                Message = requiresApproval
                    ? $"Transfer request #{transferRequest.DocNum} created and sent for approval."
                    : InventoryTransferApprovalService.IsSapApproval(approval)
                        ? $"Transfer request #{transferRequest.DocNum} created. It is a factory request, so SAP's own approval applies: " +
                          "converting it sends the transfer to SAP as a draft where a SAP approval template covers the route, and posts it where none does."
                        : $"Transfer request #{transferRequest.DocNum} created and approved as raised by an administrator. Convert it to post the transfer.",
                TransferRequest = transferRequestDto,
                RequiresApproval = requiresApproval
            };
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning(ex, "Validation error creating transfer request");
            return Errors.InventoryTransfer.ValidationFailed(ex.Message);
        }
        catch (OperationCanceledException) when (!postCommitted && cancellationToken.IsCancellationRequested)
        {
            // Cancelled while still preparing. Nothing reached SAP, so there is nothing to recover.
            return Errors.InventoryTransfer.CreationFailed("Request was canceled by the client");
        }
        catch (OperationCanceledException ex) when (!postCommitted)
        {
            logger.LogError(ex, "Timeout or connection abort creating transfer request");
            return Errors.InventoryTransfer.SapTimeout;
        }
        catch (OperationCanceledException ex)
        {
            // Past the commit point nothing can cancel this but the SAP client's own timeout, and
            // the document may well have been created before the reply was lost. Send the user to
            // check SAP rather than offering a retry that would post it twice.
            logger.LogError(
                ex,
                "Transfer request post to SAP was aborted after it began; the document may exist in SAP");
            return Errors.InventoryTransfer.SapPostUncertain;
        }
        catch (SapRequestRejectedException rejected)
        {
            // SAP answered, and the answer was no: nothing exists, and the claim is given back.
            logger.LogWarning(rejected, "SAP refused the transfer request");
            return Errors.InventoryTransfer.CreationFailed(rejected.SapMessage);
        }
        catch (Exception ex) when (postCommitted && !SapFailureClassifier.DefinitelyNotCommitted(ex))
        {
            // Past the commit point a dropped connection, an unreadable reply or a failure writing
            // the approval row all leave the document possibly in SAP. Reporting any of them as a
            // plain failure invited the retry that raises a second transfer request.
            logger.LogError(ex, "Transfer request post failed after it began; the document may exist in SAP");
            return Errors.InventoryTransfer.SapPostUncertain;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Network error connecting to SAP Service Layer");
            return Errors.InventoryTransfer.SapConnectionError(ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating transfer request");
            return Errors.InventoryTransfer.CreationFailed(ex.Message);
        }
    }

    private Task<List<string>> ValidateTransferRequestQuantitiesAsync(CreateTransferRequestDto request, CancellationToken cancellationToken)
        => UomQuantityValidation.ValidateAndNormalizeLineQuantitiesAsync(
            context,
            request.Lines,
            line => line.ItemCode,
            line => line.Quantity,
            line => line.UoMCode,
            (line, uomCode) => line.UoMCode = uomCode,
            cancellationToken);
}
