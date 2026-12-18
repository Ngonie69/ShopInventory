using MediatR;
using ShopInventory.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.DTOs;
using ShopInventory.Features.PurchaseOrders.Commands.ApprovePurchaseOrder;
using ShopInventory.Features.PurchaseOrders.Commands.CreatePurchaseOrder;
using ShopInventory.Features.PurchaseOrders.Commands.DeletePurchaseOrder;
using ShopInventory.Features.PurchaseOrders.Commands.ReceivePurchaseOrder;
using ShopInventory.Features.PurchaseOrders.Commands.UpdatePurchaseOrder;
using ShopInventory.Features.PurchaseOrders.Commands.UpdatePurchaseOrderStatus;
using ShopInventory.Features.PurchaseOrders.Commands.UploadPurchaseOrderDocument;
using ShopInventory.Features.PurchaseOrders.Queries.GetAllPurchaseOrders;
using ShopInventory.Features.PurchaseOrders.Queries.GetPurchaseOrderById;
using ShopInventory.Features.PurchaseOrders.Queries.GetPurchaseOrderByNumber;
using ShopInventory.Features.PurchaseOrders.Queries.GetPurchaseOrderDocuments;
using ShopInventory.Features.PurchaseOrders.Queries.GetPurchaseOrderFromSAPByDocEntry;
using ShopInventory.Features.PurchaseOrders.Queries.GetPurchaseOrdersFromSAP;
using ShopInventory.Models.Entities;
using System.Security.Claims;

namespace ShopInventory.Controllers;

[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
[Produces("application/json")]
public class PurchaseOrderController(IMediator mediator) : ApiControllerBase
{
    /// <summary>
    /// List local purchase orders
    /// </summary>
    [HttpGet]
    [RequirePermission(Permission.ViewPurchaseOrders)]
    public async Task<IActionResult> GetAll(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] PurchaseOrderStatus? status = null,
        [FromQuery] string? cardCode = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] bool includeSummary = false,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetAllPurchaseOrdersQuery(page, pageSize, status, cardCode, fromDate, toDate, includeSummary), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List SAP purchase orders
    /// </summary>
    [HttpGet("sap")]
    [RequirePermission(Permission.ViewPurchaseOrders)]
    public async Task<IActionResult> GetFromSAP(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? cardCode = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] PurchaseOrderStatus? status = null,
        [FromQuery] bool includeSummary = false,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPurchaseOrdersFromSAPQuery(page, pageSize, cardCode, fromDate, toDate, status, includeSummary), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One SAP purchase order
    /// </summary>
    [HttpGet("sap/{docEntry}")]
    [RequirePermission(Permission.ViewPurchaseOrders)]
    public async Task<IActionResult> GetFromSAPByDocEntry(int docEntry, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPurchaseOrderFromSAPByDocEntryQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get by ID
    /// </summary>
    [HttpGet("{id}")]
    [RequirePermission(Permission.ViewPurchaseOrders)]
    public async Task<IActionResult> GetById(int id, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPurchaseOrderByIdQuery(id), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get by order number
    /// </summary>
    [HttpGet("number/{orderNumber}")]
    [RequirePermission(Permission.ViewPurchaseOrders)]
    public async Task<IActionResult> GetByOrderNumber(string orderNumber, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPurchaseOrderByNumberQuery(orderNumber), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Create purchase order
    /// </summary>
    [HttpPost]
    [RequirePermission(Permission.CreatePurchaseOrders)]
    public async Task<IActionResult> Create([FromBody] CreatePurchaseOrderRequest request, CancellationToken cancellationToken)
    {
        // The idempotency key travels in the header, and the handler claims it: a retry under the same
        // key is answered with the document rather than creating another. See IdempotentCreate.
        request.ClientRequestId = Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyKey)
            ? idempotencyKey.FirstOrDefault()
            : null;

        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid? userId = Guid.TryParse(userIdClaim, out var uid) ? uid : null;

        var result = await mediator.Send(new CreatePurchaseOrderCommand(request, userId), cancellationToken);
        return result.Match(value => CreatedAtAction(nameof(GetById), new { id = value.Id }, value), errors => Problem(errors));
    }

    /// <summary>
    /// Update purchase order
    /// </summary>
    [HttpPut("{id}")]
    [RequirePermission(Permission.EditPurchaseOrders)]
    public async Task<IActionResult> Update(int id, [FromBody] CreatePurchaseOrderRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new UpdatePurchaseOrderCommand(id, request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Change a purchase order's status
    /// </summary>
    [HttpPatch("{id}/status")]
    [RequirePermission(Permission.EditPurchaseOrders)]
    public async Task<IActionResult> UpdateStatus(int id, [FromBody] UpdatePurchaseOrderStatusRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid? userId = Guid.TryParse(userIdClaim, out var uid) ? uid : null;

        var result = await mediator.Send(new UpdatePurchaseOrderStatusCommand(id, request.Status, userId, request.Comments), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Approve a purchase order
    /// </summary>
    [HttpPost("{id}/approve")]
    [RequirePermission(Permission.ApprovePurchaseOrders)]
    public async Task<IActionResult> Approve(int id, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid? userId = Guid.TryParse(userIdClaim, out var uid) ? uid : null;

        var result = await mediator.Send(new ApprovePurchaseOrderCommand(id, userId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Receive goods
    /// </summary>
    [HttpPost("{id}/receive")]
    [RequirePermission(Permission.ReceivePurchaseOrders)]
    public async Task<IActionResult> ReceiveItems(int id, [FromBody] ReceivePurchaseOrderRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid? userId = Guid.TryParse(userIdClaim, out var uid) ? uid : null;

        var result = await mediator.Send(new ReceivePurchaseOrderCommand(id, request, userId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Delete a purchase order
    /// </summary>
    [HttpDelete("{id}")]
    [RequirePermission(Permission.DeletePurchaseOrders)]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new DeletePurchaseOrderCommand(id), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Attach a document (multipart; poReferenceNumber, description)
    /// </summary>
    [HttpPost("documents/upload")]
    [RequirePermission(Permission.UploadPurchaseOrderDocuments)]
    public async Task<IActionResult> UploadDocument(
        IFormFile file,
        [FromForm] string poReferenceNumber,
        [FromForm] string? description,
        CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, cancellationToken);

        var result = await mediator.Send(new UploadPurchaseOrderDocumentCommand(
            poReferenceNumber, ms.ToArray(), file.FileName, file.ContentType ?? "application/octet-stream", description, userId), cancellationToken);

        return result.Match(
            value => CreatedAtAction(nameof(GetDocuments), null, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Attached documents
    /// </summary>
    /// <remarks>
    /// Sales orders as well as purchasing: the uploaded files are the customer's purchase order behind
    /// a merchandiser's sales order, and /mobile-drafts shows them in the order drawer to the cashiers
    /// and sales reps who work those orders. DocumentAttachmentAccessService already lets both roles
    /// open the files themselves.
    /// </remarks>
    [HttpGet("documents")]
    [RequirePermission(Permission.ViewPurchaseOrders, Permission.ViewSalesOrders)]
    public async Task<IActionResult> GetDocuments([FromQuery] string? poReferenceNumber, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPurchaseOrderDocumentsQuery(poReferenceNumber), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }
}
