using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Features.InventoryTransfers.Commands.CancelPendingTransfer;
using ShopInventory.Features.InventoryTransfers.Commands.CloseTransferRequest;
using ShopInventory.Features.InventoryTransfers.Commands.ConvertTransferRequest;
using ShopInventory.Features.InventoryTransfers.Commands.CreateInventoryTransfer;
using ShopInventory.Features.InventoryTransfers.Commands.CreateTransferRequest;
using ShopInventory.Features.InventoryTransfers.Commands.DecidePendingRequestEdit;
using ShopInventory.Features.InventoryTransfers.Commands.DecidePendingTransfer;
using ShopInventory.Features.InventoryTransfers.Commands.EditPendingTransferLines;
using ShopInventory.Features.InventoryTransfers.Commands.EditTransferRequest;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingRequestEdits;
using ShopInventory.Features.InventoryTransfers.Commands.RetryPendingTransferPost;
using ShopInventory.Features.InventoryTransfers.Commands.PostPendingTransferLinesInStock;
using ShopInventory.Features.InventoryTransfers.Commands.RecordPendingTransferSapDocument;
using ShopInventory.Features.InventoryTransfers.Commands.WithdrawPendingTransfer;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingTransferStockCheck;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingTransferById;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingTransfers;
using ShopInventory.Features.InventoryTransfers.Queries.GetPagedTransferRequests;
using ShopInventory.Features.InventoryTransfers.Queries.GetPagedTransfers;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransferByDocEntry;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransferRequestByDocEntry;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransferRequestStock;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransferRequestsByWarehouse;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransfersByDate;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransfersByDateRange;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransfersByWarehouse;
using ShopInventory.Common.Security;

namespace ShopInventory.Controllers;

// Every write carries a gate narrower than "ApiAccess": stock.transfer to raise a request, and the
// transfer approvers (UserRoles.InventoryTransferRoles on /inventory-transfers) for the rest.
[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
public class InventoryTransferController(IMediator mediator, ICallerAccountReader callerAccounts) : ApiControllerBase
{
    /// <summary>
    /// Submits an inventory transfer. The transfer is held and only posts to SAP once every
    /// stage of the configured approval process has approved it, so this returns 202 Accepted.
    /// An administrator's transfer is approved as it is raised and posts at once: 201 Created
    /// with the SAP document, or 202 with the held record when SAP turned the post away.
    /// </summary>
    [HttpPost]
    [RequirePermission(Permission.TransferStock, Permission.TransferInventory)]
    [ProducesResponseType(typeof(InventoryTransferCreatedResponseDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(InventoryTransferCreatedResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateInventoryTransfer(
        [FromBody] CreateInventoryTransferRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        if (string.IsNullOrWhiteSpace(request.ClientRequestId) && Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyValues))
        {
            request.ClientRequestId = idempotencyValues.FirstOrDefault();
        }

        var result = await mediator.Send(new CreateInventoryTransferCommand(request, userId.Value), cancellationToken);
        return result.Match(
            value =>
            {
                // Held, or approved but not yet in SAP: either way there is no SAP document to point
                // at, only the held record.
                if (value.Transfer is null && value.PendingTransfer is not null)
                {
                    value.StatusUrl = Url.Action(
                        nameof(GetPendingInventoryTransfer), null, new { id = value.PendingTransfer.Id }, Request.Scheme);
                    return Accepted(value.StatusUrl, value);
                }

                if (value.WasQueued)
                {
                    value.StatusUrl = !string.IsNullOrWhiteSpace(value.QueueExternalReference)
                        ? Url.Action("GetTransferQueueStatus", "DesktopIntegration", new { externalReference = value.QueueExternalReference }, Request.Scheme)
                        : null;
                    return Accepted(value);
                }

                return CreatedAtAction(nameof(GetInventoryTransferByDocEntry), new { docEntry = value.Transfer!.DocEntry }, value);
            },
            errors => Problem(errors));
    }

    #region Pending (approval-held) Transfer Endpoints

    /// <summary>
    /// Lists direct inventory transfers held for approval. Defaults to those still awaiting a
    /// decision; <paramref name="fromDate"/> and <paramref name="toDate"/> bound when they were
    /// raised, both inclusive.
    /// </summary>
    [HttpGet("pending")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(PendingInventoryTransferListResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingInventoryTransfers(
        [FromQuery] string? status = null,
        [FromQuery] string? warehouseCode = null,
        [FromQuery] bool mineOnly = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetPendingTransfersQuery(userId.Value, status, warehouseCode, mineOnly, page, pageSize, fromDate, toDate),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One held transfer, posting status included
    /// </summary>
    [HttpGet("pending/{id:guid}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(PendingInventoryTransferDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPendingInventoryTransfer(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new GetPendingTransferByIdQuery(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Records an approval decision. Depot controllers may only decide on transfers whose
    /// source warehouse is one of their assigned warehouses.
    /// </summary>
    [HttpPost("pending/{id:guid}/decision")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DecidePendingInventoryTransfer(
        Guid id,
        [FromBody] SubmitPendingTransferDecisionDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new DecidePendingTransferCommand(id, userId.Value, request.Decision, request.StageId, request.Remarks, request.LinesVersion), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Re-attempts the SAP post for a transfer that was approved but failed to post.
    /// </summary>
    [HttpPost("pending/{id:guid}/post")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> RetryPendingInventoryTransferPost(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new RetryPendingTransferPostCommand(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Measures a held transfer's lines against the source warehouse's stock as it stands now.
    /// </summary>
    [HttpGet("pending/{id:guid}/stock-check")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock,Manager")]
    [ProducesResponseType(typeof(PendingTransferStockCheckResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> CheckPendingInventoryTransferStock(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new GetPendingTransferStockCheckQuery(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Posts the lines of an approved transfer that the depot can fill, leaving the short ones out.
    /// </summary>
    [HttpPost("pending/{id:guid}/post-in-stock")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> PostPendingInventoryTransferLinesInStock(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new PostPendingTransferLinesInStockCommand(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Changes the lines of a transfer that is waiting for approval, or approved and not yet in SAP:
    /// lowers, raises or takes out a line, or adds an item. Asking for less keeps the approvals given so
    /// far; asking for more clears them and asks the approvers again. Each change is audited.
    /// </summary>
    [HttpPut("pending/{id:guid}/lines")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> EditPendingInventoryTransferLines(
        Guid id,
        [FromBody] EditPendingTransferLinesDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new EditPendingTransferLinesCommand(id, userId.Value, request.Lines, request.Reason, request.AddedLines, request.LinesVersion),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Withdraws an approved transfer that failed to post, instead of retrying it.
    /// </summary>
    [HttpPost("pending/{id:guid}/withdraw")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> WithdrawPendingInventoryTransfer(
        Guid id,
        [FromBody] WithdrawPendingTransferDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new WithdrawPendingTransferCommand(id, userId.Value, request.Reason), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Records a transfer found in SAP as this held transfer's post — after a post timed out and SAP
    /// had in fact created it — so it is closed without posting it a second time.
    /// </summary>
    [HttpPost("pending/{id:guid}/record-sap-document")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> RecordPendingInventoryTransferSapDocument(
        Guid id,
        [FromBody] RecordPendingTransferSapDocumentDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new RecordPendingTransferSapDocumentCommand(id, userId.Value, request.SapDocNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Withdraws a transfer the caller submitted, before any decision has been recorded.
    /// </summary>
    [HttpPost("pending/{id:guid}/cancel")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingInventoryTransferDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> CancelPendingInventoryTransfer(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new CancelPendingTransferCommand(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    /// <summary>
    /// Transfers for a warehouse — the bare {} segment is a warehouse code, not a DocEntry. The last 90
    /// days unless fromDate / toDate say otherwise
    /// </summary>
    [HttpGet("{warehouseCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferListResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInventoryTransfersByWarehouse(
        string warehouseCode,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransfersByWarehouseQuery(warehouseCode, fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List a warehouse's inventory transfers, paginated
    /// </summary>
    [HttpGet("{warehouseCode}/paged")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferListResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPagedInventoryTransfers(
        string warehouseCode, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPagedTransfersQuery(warehouseCode, page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's transfers on one date
    /// </summary>
    [HttpGet("{warehouseCode}/date/{date}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferDateResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInventoryTransfersByDate(string warehouseCode, string date, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransfersByDateQuery(warehouseCode, date), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's transfers between two dates
    /// </summary>
    [HttpGet("{warehouseCode}/daterange")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferDateResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInventoryTransfersByDateRange(
        string warehouseCode, [FromQuery] string fromDate, [FromQuery] string toDate,
        [FromQuery] int? page = null, [FromQuery] int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetTransfersByDateRangeQuery(warehouseCode, fromDate, toDate, page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get one transfer's details
    /// </summary>
    [HttpGet("detail/{docEntry:int}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInventoryTransferByDocEntry(int docEntry, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferByDocEntryQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #region Transfer Request Endpoints

    /// <summary>
    /// Create a transfer request
    /// </summary>
    [HttpPost("request")]
    [RequirePermission(Permission.TransferStock, Permission.TransferInventory)]
    [ProducesResponseType(typeof(TransferRequestCreatedResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateTransferRequest(
        [FromBody] CreateTransferRequestDto request, CancellationToken cancellationToken)
    {
        // The idempotency key travels in the header, and the handler claims it: a retry under the same
        // key is answered with the document rather than creating another. See IdempotentCreate.
        request.ClientRequestId = Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyKey)
            ? idempotencyKey.FirstOrDefault()
            : null;

        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new CreateTransferRequestCommand(request, userId.Value), cancellationToken);
        return result.Match(
            value => CreatedAtAction(nameof(GetTransferRequestByDocEntry), new { docEntry = value.TransferRequest!.DocEntry }, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Authorize a request and generate the SAP transfer. Admin, StockController, WashBay, DepotController, ShopStock
    /// </summary>
    [HttpPost("request/{docEntry:int}/convert")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(TransferRequestConvertedResponseDto), StatusCodes.Status201Created)]
    public async Task<IActionResult> ConvertTransferRequestToTransfer(int docEntry, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new ConvertTransferRequestCommand(docEntry, userId.Value, Username: await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken)), cancellationToken);
        return result.Match(
            value => value.Transfer is null
                ? Ok(value)
                : CreatedAtAction(nameof(GetInventoryTransferByDocEntry), new { docEntry = value.Transfer.DocEntry }, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// What the source warehouse holds of each item on a request, read live from SAP, less what
    /// tills have sold there that SAP does not have yet. fromWarehouse checks every line against
    /// another warehouse; each item names one more item code to read that is not on the request yet.
    /// </summary>
    [HttpGet("request/{docEntry:int}/stock")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock,Manager")]
    [ProducesResponseType(typeof(TransferRequestStockResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTransferRequestStock(
        int docEntry,
        [FromQuery] string? fromWarehouse,
        [FromQuery(Name = "item")] string[]? items,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new GetTransferRequestStockQuery(docEntry, fromWarehouse, items?.Take(50).ToList()), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Close a request in SAP without converting it. Admin, StockController, WashBay, DepotController, ShopStock
    /// </summary>
    [HttpPost("request/{docEntry:int}/close")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> CloseTransferRequest(int docEntry, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new CloseTransferRequestCommand(docEntry, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Changes an open transfer request: quantities may be adjusted, lines dropped or added, either
    /// warehouse reassigned, and the due date and comments changed. Callers assigned the source warehouse write straight to SAP; anyone
    /// else has the change held for approval, so this can answer 202 Accepted. A warehouse-scoped
    /// caller may only name warehouses assigned to them, which is refused with 403 rather than
    /// held.
    /// </summary>
    [HttpPatch("request/{docEntry:int}")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(TransferRequestEditResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(TransferRequestEditResponseDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> EditTransferRequest(
        int docEntry,
        [FromBody] EditTransferRequestDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new EditTransferRequestCommand(docEntry, request, userId.Value), cancellationToken);
        return result.Match(
            value => value.RequiresApproval ? Accepted(value) : Ok(value),
            errors => Problem(errors));
    }

    #region Held Transfer Request Changes

    /// <summary>
    /// Lists changes to transfer requests that are held for approval. Defaults to those still
    /// awaiting a decision.
    /// </summary>
    [HttpGet("request-edits")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(PendingTransferRequestEditListResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingRequestEdits(
        [FromQuery] string? status = null,
        [FromQuery] int? requestDocEntry = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetPendingRequestEditsQuery(userId.Value, status, requestDocEntry, page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One held change
    /// </summary>
    [HttpGet("request-edits/{id:guid}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(PendingTransferRequestEditDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPendingRequestEdit(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new GetPendingRequestEditByIdQuery(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Approves or rejects a held change. Approving the final stage writes it to SAP.
    /// </summary>
    [HttpPost("request-edits/{id:guid}/decision")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingTransferRequestEditDecisionResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DecidePendingRequestEdit(
        Guid id,
        [FromBody] SubmitPendingTransferDecisionDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new DecidePendingRequestEditCommand(id, userId.Value, request.Decision, request.StageId, request.Remarks),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Withdraws a change the caller proposed, before any decision has been recorded.
    /// </summary>
    [HttpPost("request-edits/{id:guid}/cancel")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    [ProducesResponseType(typeof(PendingTransferRequestEditDecisionResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> CancelPendingRequestEdit(Guid id, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new CancelPendingRequestEditCommand(id, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    /// <summary>
    /// One transfer request
    /// </summary>
    [HttpGet("request/{docEntry:int}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(InventoryTransferRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTransferRequestByDocEntry(int docEntry, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferRequestByDocEntryQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's transfer requests: those raised in the last 90 days (or since fromDate), and every one still open
    /// </summary>
    [HttpGet("requests/{warehouseCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(TransferRequestListResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTransferRequestsByWarehouse(
        string warehouseCode,
        [FromQuery] DateTime? fromDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferRequestsByWarehouseQuery(warehouseCode, fromDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Lists transfer requests newest first. <paramref name="status"/> filters on the SAP document
    /// status — "open", "closed", or "all" (the default). Most of the eleven thousand requests in
    /// SAP are closed, so a screen that actions requests should ask for open ones.
    /// <paramref name="fromWarehouse"/> and <paramref name="toWarehouse"/> keep only requests whose
    /// header names that warehouse at that end.
    /// <paramref name="includeLines"/> false reads each request's header only: no lines, and neither
    /// <c>transferType</c> nor <c>sapApprovalTemplates</c>, which are worked out from them, so both
    /// keep their defaults. For lists that show only numbers, warehouses and dates, or a count.
    /// </summary>
    [HttpGet("requests")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    [ProducesResponseType(typeof(TransferRequestListResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetPagedTransferRequests(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? status = null,
        [FromQuery] string? fromWarehouse = null,
        [FromQuery] string? toWarehouse = null,
        [FromQuery] bool includeLines = true,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetPagedTransferRequestsQuery(page, pageSize, status, fromWarehouse, toWarehouse, includeLines),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion
}
