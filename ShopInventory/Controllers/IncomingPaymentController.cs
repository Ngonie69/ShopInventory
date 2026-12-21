using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Features.IncomingPayments.Commands.CreateIncomingPayment;
using ShopInventory.Features.IncomingPayments.Commands.UploadPaymentAttachment;
using ShopInventory.Features.IncomingPayments.Queries.GetPagedPayments;
using ShopInventory.Features.IncomingPayments.Queries.GetPaymentByDocEntry;
using ShopInventory.Features.IncomingPayments.Queries.GetPaymentByDocNum;
using ShopInventory.Features.IncomingPayments.Queries.GetPaymentsByCustomer;
using ShopInventory.Features.IncomingPayments.Queries.GetPaymentsByDateRange;
using ShopInventory.Features.IncomingPayments.Queries.GetQueueStatus;
using ShopInventory.Features.IncomingPayments.Queries.GetTodaysPayments;
using System.Security.Claims;
using ShopInventory.Middleware;

namespace ShopInventory.Controllers;

[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
public class IncomingPaymentController(IMediator mediator) : ApiControllerBase
{
    private string? GetUserId() =>
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("client_id")?.Value;

    /// <summary>
    /// Creates a new incoming payment in SAP Business One
    /// </summary>
    /// <remarks>
    /// payments.create: a cashier on /payments/create. Under "ApiAccess" alone any staff login could
    /// post a receipt against any customer's account in SAP.
    /// </remarks>
    [HttpPost]
    [RequirePermission(Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentCreatedResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(IncomingPaymentCreatedResponseDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> CreateIncomingPayment(
        [FromBody] CreateIncomingPaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ClientRequestId) && Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyValues))
        {
            request.ClientRequestId = idempotencyValues.FirstOrDefault();
        }

        var result = await mediator.Send(new CreateIncomingPaymentCommand(request, GetUserId()), cancellationToken);
        return result.Match(
            value =>
            {
                if (value.WasQueued)
                {
                    value.StatusUrl = !string.IsNullOrWhiteSpace(value.QueueExternalReference)
                        ? Url.Action(nameof(GetIncomingPaymentQueueStatus), "IncomingPayment", new { externalReference = value.QueueExternalReference }, Request.Scheme)
                        : null;

                    return Accepted(value);
                }

                return CreatedAtAction(nameof(GetIncomingPaymentByDocEntry), new { docEntry = value.Payment!.DocEntry }, value);
            },
            errors => Problem(errors));
    }

    /// <summary>
    /// Gets queue status for a deferred incoming payment
    /// </summary>
    [HttpGet("queue/{externalReference}")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentQueueStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetIncomingPaymentQueueStatus(
        string externalReference,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetQueueStatusQuery(externalReference), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Upload an attachment for an incoming payment
    /// </summary>
    [HttpPost("{docEntry:int}/attachment")]
    [RequirePermission(Permission.CreatePayments)]
    [ProducesResponseType(typeof(DocumentAttachmentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [MaxRequestBodySize(20 * 1024 * 1024)]
    public async Task<IActionResult> UploadAttachment(
        int docEntry,
        IFormFile file,
        [FromForm] string? description = null,
        CancellationToken cancellationToken = default)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new ErrorResponseDto { Message = "No file uploaded" });

        var allowedTypes = new[] { "image/jpeg", "image/png", "image/webp", "application/pdf" };
        if (!allowedTypes.Contains(file.ContentType, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new ErrorResponseDto { Message = "Invalid file type. Only JPEG, PNG, WebP images and PDF files are allowed." });

        var userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var uid) ? uid : Guid.Empty;
        using var stream = file.OpenReadStream();

        var result = await mediator.Send(
            new UploadPaymentAttachmentCommand(docEntry, stream, file.FileName, file.ContentType, description, userId),
            cancellationToken);

        return result.Match(
            value => Created($"api/incomingpayment/{docEntry}/attachment/{value.Id}", value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Gets all incoming payments with pagination
    /// </summary>
    [HttpGet]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentListResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetIncomingPayments(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPagedPaymentsQuery(page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Gets a specific incoming payment by DocEntry
    /// </summary>
    [HttpGet("{docEntry:int}")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetIncomingPaymentByDocEntry(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPaymentByDocEntryQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Gets an incoming payment by DocNum
    /// </summary>
    [HttpGet("docnum/{docNum:int}")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetIncomingPaymentByDocNum(
        int docNum,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPaymentByDocNumQuery(docNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Gets incoming payments for a specific customer
    /// </summary>
    [HttpGet("customer/{cardCode}")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentDateResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetIncomingPaymentsByCustomer(
        string cardCode,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPaymentsByCustomerQuery(cardCode, fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Gets incoming payments within a date range
    /// </summary>
    [HttpGet("daterange")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentDateResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetIncomingPaymentsByDateRange(
        [FromQuery] DateTime fromDate,
        [FromQuery] DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPaymentsByDateRangeQuery(fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Gets today's incoming payments
    /// </summary>
    [HttpGet("today")]
    [RequirePermission(Permission.ViewPayments, Permission.CreatePayments)]
    [ProducesResponseType(typeof(IncomingPaymentDateResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetTodaysIncomingPayments(CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetTodaysPaymentsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }
}
