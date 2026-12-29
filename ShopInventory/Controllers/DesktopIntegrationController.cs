using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.Models;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CancelQueuedInvoice;
using ShopInventory.Features.DesktopIntegration.Commands.CancelQueuedTransfer;
using ShopInventory.Features.DesktopIntegration.Commands.CancelReservation;
using ShopInventory.Features.DesktopIntegration.Commands.CloseTransferRequest;
using ShopInventory.Features.DesktopIntegration.Commands.ConfirmReservation;
using ShopInventory.Features.DesktopIntegration.Commands.ConvertSalesOrderToInvoice;
using ShopInventory.Features.DesktopIntegration.Commands.ConvertTransferRequest;
using ShopInventory.Features.DesktopIntegration.Commands.CreateInvoiceDirect;
using ShopInventory.Features.DesktopIntegration.Commands.CreateQueuedInvoice;
using ShopInventory.Features.DesktopIntegration.Commands.CreateQueuedTransfer;
using ShopInventory.Features.DesktopIntegration.Commands.CreateReservation;
using ShopInventory.Features.DesktopIntegration.Commands.CreateTransfer;
using ShopInventory.Features.DesktopIntegration.Commands.CreateTransferRequest;
using ShopInventory.Features.DesktopIntegration.Commands.CreateVendorForAccount;
using ShopInventory.Features.DesktopIntegration.Commands.RenewReservation;
using ShopInventory.Features.DesktopIntegration.Commands.RetryQueuedInvoice;
using ShopInventory.Features.DesktopIntegration.Commands.RetryQueuedTransfer;
using ShopInventory.Features.DesktopIntegration.Commands.ValidateTransfer;
using ShopInventory.Features.DesktopIntegration.Queries.DownloadInvoicePdf;
using ShopInventory.Features.DesktopIntegration.Queries.GetAvailableBatches;
using ShopInventory.Features.DesktopIntegration.Queries.GetCreditNoteByDocNum;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoice;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoiceByDocNum;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByCustomer;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByDateRange;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesRequiringReview;
using ShopInventory.Features.DesktopIntegration.Queries.GetItemStock;
using ShopInventory.Features.DesktopIntegration.Queries.GetItemTaxRates;
using ShopInventory.Features.DesktopIntegration.Queries.GetPagedInvoices;
using ShopInventory.Features.DesktopIntegration.Queries.GetPagedTransferRequests;
using ShopInventory.Features.DesktopIntegration.Queries.GetPagedTransfers;
using ShopInventory.Features.DesktopIntegration.Queries.GetPendingQueue;
using ShopInventory.Features.DesktopIntegration.Queries.GetPendingTransferQueue;
using ShopInventory.Features.DesktopIntegration.Queries.GetQueueStats;
using ShopInventory.Features.DesktopIntegration.Queries.GetQueueStatus;
using ShopInventory.Features.DesktopIntegration.Queries.GetQueueStatusByReservation;
using ShopInventory.Features.DesktopIntegration.Queries.GetReservation;
using ShopInventory.Features.DesktopIntegration.Queries.GetReservationByReference;
using ShopInventory.Features.DesktopIntegration.Queries.GetReservedStockSummary;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransfer;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferQueueStats;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferQueueStatus;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferRequest;
using ShopInventory.Features.DesktopIntegration.Queries.GetCreditReturns;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferAdjustments;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferRequestItems;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferRequestsByWarehouse;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransfersByDateRange;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransfersByWarehouse;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransfersRequiringReview;
using ShopInventory.Features.DesktopIntegration.Queries.ListReservations;
using ShopInventory.Features.DesktopIntegration.Queries.ValidateInvoice;
using ShopInventory.Features.DesktopIntegration.Queries.ValidateStockAvailability;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Features.DesktopIntegration.Commands.ConsolidateDailySales;
using ShopInventory.Features.DesktopIntegration.Commands.FetchDailyStock;
using ShopInventory.Features.DesktopIntegration.Commands.RefreshWarehouseStock;
using ShopInventory.Features.DesktopIntegration.Commands.PostDesktopSaleToSap;
using ShopInventory.Features.DesktopIntegration.Commands.PostDesktopSalesToSap;
using ShopInventory.Features.DesktopIntegration.Commands.RetryDesktopSaleFiscalisation;
using ShopInventory.Features.DesktopIntegration.Commands.TriggerTransferListenerCheck;
using ShopInventory.Features.DesktopIntegration.Queries.GetTransferListenerStatus;
using ShopInventory.Features.DesktopIntegration.Queries.GenerateEndOfDayReport;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSales;
using ShopInventory.Features.DesktopIntegration.Queries.GetCounterMonthOnMonth;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReview;
using ShopInventory.Features.DesktopIntegration.Commands.SendDesktopSalesReviewEmail;
using ShopInventory.Features.DesktopIntegration.Commands.UpdateDesktopSalesReviewSchedule;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReviewSchedule;
using ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;
using ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;
using ShopInventory.Features.DesktopIntegration.Queries.GetSalePaymentOptions;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReviewPdf;
using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;
using ShopInventory.Middleware;
using ShopInventory.Features.DesktopIntegration.Queries.GetLocalStock;
using ShopInventory.Features.DesktopIntegration.Queries.GetMonitoredWarehouses;
using ShopInventory.Features.DesktopIntegration.Commands.UpdateMonitoredWarehouses;
using ShopInventory.Features.DesktopIntegration.Queries.GetVendorsForAccount;
using ShopInventory.Features.Prices.Queries.GetPricesByPriceList;
using ShopInventory.Features.Prices.Queries.GetPriceLists;
using ShopInventory.Features.Prices.Queries.GetItemPriceFromList;
using ShopInventory.Features.Prices.Queries.GetPricesByBusinessPartner;
using ShopInventory.Features.Prices.Commands.SyncPriceCatalog;
using ShopInventory.Features.Prices.Commands.SyncSpecialPrices;
using ShopInventory.Features.Prices.Commands.SyncItemPricesForPriceList;
using ShopInventory.Features.Prices.Commands.SyncPriceLists;
using ShopInventory.Services;
using System.Security.Claims;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Features.DesktopIntegration;

namespace ShopInventory.Controllers;

// "ApiAccess" admits every staff role, so every write here carries a narrower gate of its own:
// invoices.create for reservations and invoices (none of the apps call them; tills post /sales),
// edit/void for the invoice queue, Admin/ApiUser for the transfer queue (as for queuing a transfer),
// stock.transfer for transfer requests, sync.manage for the price syncs (Settings → Data Sync is
// Admin only), and the posting roles without Manager, who reads sales and raises none.
// scripts/check_api_write_gates.py fails CI on a write that has none. The integration callbacks are
// on DesktopIntegrationCallbacksController, under "ServiceKeyOnly".
[ServiceFilter(typeof(DesktopIntegrationAuditFilter))]
[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
public class DesktopIntegrationController(
    IMediator mediator,
    IServiceScopeFactory scopeFactory,
    ICallerAccountReader callerAccounts) : ApiControllerBase
{
    private string? GetUserId() =>
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("client_id")?.Value;

    #region Stock Reservations

    /// <summary>
    /// Create stock reservation (holds inventory)
    /// </summary>
    [HttpPost("reservations")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> CreateReservation(
        [FromBody] CreateStockReservationRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new CreateReservationCommand(request, GetUserId()), cancellationToken);
        return result.Match(
            value => CreatedAtAction(nameof(GetReservation), new { reservationId = value.Reservation?.ReservationId }, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Get reservation details
    /// </summary>
    [HttpGet("reservations/{reservationId}")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetReservation(
        string reservationId,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetReservationQuery(reservationId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Find a reservation by the caller's own reference
    /// </summary>
    [HttpGet("reservations/by-reference/{externalReferenceId}")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetReservationByReference(
        string externalReferenceId,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetReservationByReferenceQuery(externalReferenceId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List reservations
    /// </summary>
    [HttpGet("reservations")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> ListReservations(
        [FromQuery] string? sourceSystem = null,
        [FromQuery] string? status = null,
        [FromQuery] string? cardCode = null,
        [FromQuery] string? externalReferenceId = null,
        [FromQuery] bool activeOnly = true,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new ListReservationsQuery(sourceSystem, status, cardCode, externalReferenceId, activeOnly, page, pageSize),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Confirm and post to SAP
    /// </summary>
    [HttpPost("reservations/confirm")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> ConfirmReservation(
        [FromBody] ConfirmReservationRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new ConfirmReservationCommand(request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Cancel reservation
    /// </summary>
    [HttpPost("reservations/cancel")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> CancelReservation(
        [FromBody] CancelReservationRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new CancelReservationCommand(request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Extend a reservation before it expires
    /// </summary>
    [HttpPost("reservations/renew")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> RenewReservation(
        [FromBody] RenewReservationRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RenewReservationCommand(request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Stock Information

    /// <summary>
    /// One item's stock
    /// </summary>
    [HttpGet("stock/{warehouseCode}/{itemCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetAvailableStock(
        string warehouseCode,
        string itemCode,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetItemStockQuery(warehouseCode, itemCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's stock (itemCodes, comma-separated)
    /// </summary>
    [HttpGet("stock/{warehouseCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetAvailableStockBulk(
        string warehouseCode,
        [FromQuery] string? itemCodes = null,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetReservedStockSummaryQuery(warehouseCode, itemCodes), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List the batches available for one item in one warehouse
    /// </summary>
    [HttpGet("stock/{warehouseCode}/{itemCode}/batches")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetAvailableBatches(
        string warehouseCode,
        string itemCode,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetAvailableBatchesQuery(warehouseCode, itemCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Validate stock availability for a set of lines
    /// </summary>
    [HttpPost("stock/validate")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> ValidateStockAvailability(
        [FromBody] ValidateStockRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new ValidateStockAvailabilityQuery(request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Quick Invoice (Reserve + Confirm in one call)

    /// <summary>
    /// Reserve and confirm in one call, on the request
    /// </summary>
    [HttpPost("invoices")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> CreateInvoiceDirect(
        [FromBody] CreateDesktopInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new CreateInvoiceDirectCommand(request, GetUserId()), cancellationToken);
        return result.Match(
            value =>
            {
                if (value.WasQueued)
                {
                    value.StatusUrl = Url.Action(nameof(GetQueueStatusByReservation), new { reservationId = value.ReservationId });
                    return Accepted(value);
                }

                return CreatedAtAction(nameof(GetReservation), new { reservationId = value.ReservationId }, value);
            },
            errors => Problem(errors));
    }

    #endregion

    #region Queued Invoice (Reserve + Queue for batch posting)

    /// <summary>
    /// Queue an invoice for async posting
    /// </summary>
    [HttpPost("invoices/queued")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> CreateQueuedInvoice(
        [FromBody] CreateDesktopInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new CreateQueuedInvoiceCommand(request, GetUserId()), cancellationToken);
        return result.Match(value => Accepted(value), errors => Problem(errors));
    }

    /// <summary>
    /// Check queue status by the caller's own reference
    /// </summary>
    [HttpGet("queue/{externalReference}")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetQueueStatus(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetQueueStatusQuery(externalReference), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Check queue status by reservation
    /// </summary>
    [HttpGet("queue/by-reservation/{reservationId}")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetQueueStatusByReservation(
        string reservationId,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetQueueStatusByReservationQuery(reservationId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List invoices waiting to post to SAP
    /// </summary>
    [HttpGet("queue")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetPendingQueue(
        [FromQuery] string? sourceSystem = null,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPendingQueueQuery(sourceSystem, limit), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Queue entries needing a human look
    /// </summary>
    [HttpGet("queue/review")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetInvoicesRequiringReview(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetInvoicesRequiringReviewQuery(limit), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Invoice queue counts
    /// </summary>
    [HttpGet("queue/stats")]
    [RequirePermission(Permission.ViewInvoices)]
    public async Task<IActionResult> GetQueueStats(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetQueueStatsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Drop a queue entry
    /// </summary>
    [HttpDelete("queue/{externalReference}")]
    [RequirePermission(Permission.VoidInvoices)]
    public async Task<IActionResult> CancelQueuedInvoice(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        var result = await mediator.Send(new CancelQueuedInvoiceCommand(externalReference, userId), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Retry a failed queue entry
    /// </summary>
    [HttpPost("queue/{externalReference}/retry")]
    [RequirePermission(Permission.EditInvoices)]
    public async Task<IActionResult> RetryQueuedInvoice(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RetryQueuedInvoiceCommand(externalReference), cancellationToken);
        return result.Match(_ => Ok(new { message = "Invoice will be retried shortly", status = "Pending" }), errors => Problem(errors));
    }

    #endregion

    #region Invoice Retrieval

    // The two reads a till makes carry no role gate: InvoiceReadScope limits each caller to the
    // accounts it sells as. The rest are the office's, on InvoiceController's roles.
    private async Task<ErrorOr<CallerAccount>> ReadInvoiceCallerAsync(CancellationToken cancellationToken)
    {
        var caller = await callerAccounts.ReadAsync(User, cancellationToken);
        return !caller.IsError && caller.Value.IsServiceCaller && !ApiKeyServiceCaller.IsServiceCall(User)
            ? Errors.DesktopSales.SalesReadNotPermitted
            : caller;
    }

    /// <summary>
    /// One invoice
    /// </summary>
    [HttpGet("invoices/{docEntry:int}")]
    public async Task<IActionResult> GetInvoice(int docEntry, CancellationToken cancellationToken)
    {
        var caller = await ReadInvoiceCallerAsync(cancellationToken);
        if (caller.IsError)
            return Problem(caller.Errors);

        var result = await mediator.Send(new GetInvoiceQuery(docEntry, caller.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One invoice by DocNum
    /// </summary>
    [HttpGet("invoices/by-docnum/{docNum:int}")]
    [Authorize(Roles = "Admin,ApiUser,Cashier,StockController,Manager")]
    public async Task<IActionResult> GetInvoiceByDocNum(int docNum, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetInvoiceByDocNumQuery(docNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One credit note by DocNum
    /// </summary>
    [HttpGet("credit-notes/by-docnum/{docNum:int}")]
    [Authorize(Roles = "Admin,ApiUser,Cashier,StockController,Manager")]
    public async Task<IActionResult> GetCreditNoteByDocNum(int docNum, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetCreditNoteByDocNumQuery(docNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A customer's invoices
    /// </summary>
    [HttpGet("invoices/customer/{cardCode}")]
    public async Task<IActionResult> GetInvoicesByCustomer(
        string cardCode,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        var caller = await ReadInvoiceCallerAsync(cancellationToken);
        if (caller.IsError)
            return Problem(caller.Errors);

        var result = await mediator.Send(
            new GetInvoicesByCustomerQuery(cardCode, caller.Value, fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Invoices between two dates (fromDate, toDate, both required)
    /// </summary>
    [HttpGet("invoices/date-range")]
    [Authorize(Roles = "Admin,ApiUser,Cashier,StockController,Manager")]
    public async Task<IActionResult> GetInvoicesByDateRange(
        [FromQuery] DateTime fromDate,
        [FromQuery] DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetInvoicesByDateRangeQuery(fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Invoices, paginated
    /// </summary>
    [HttpGet("invoices/paged")]
    [Authorize(Roles = "Admin,ApiUser,Cashier,StockController,Manager")]
    public async Task<IActionResult> GetPagedInvoices(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPagedInvoicesQuery(page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// An invoice as a PDF
    /// </summary>
    [HttpGet("invoices/{docEntry:int}/pdf")]
    [Authorize(Roles = "Admin,ApiUser,Cashier,StockController,Manager")]
    public async Task<IActionResult> DownloadInvoicePdf(
        int docEntry,
        [FromQuery] string? fiscalQrCode,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new DownloadInvoicePdfQuery(docEntry, fiscalQrCode), cancellationToken);
        return result.Match(
            value => File(value.PdfBytes, "application/pdf", value.FileName),
            errors => Problem(errors));
    }

    /// <summary>
    /// Validate an invoice and its batch allocations. autoAllocateBatches defaults to true and allocationStrategy to FEFO
    /// </summary>
    [HttpPost("invoices/validate")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> ValidateInvoice(
        [FromBody] CreateDesktopInvoiceRequest request,
        [FromQuery] bool autoAllocateBatches = true,
        [FromQuery] BatchAllocationStrategy allocationStrategy = BatchAllocationStrategy.FEFO,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new ValidateInvoiceQuery(request, autoAllocateBatches, allocationStrategy),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Sales Order to Invoice Conversion

    /// <summary>
    /// Convert a sales order to an invoice
    /// </summary>
    [HttpPost("sales-orders/convert-to-invoice")]
    [RequirePermission(Permission.CreateInvoices)]
    public async Task<IActionResult> ConvertSalesOrderToInvoice(
        [FromBody] ConvertSalesOrderToInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new ConvertSalesOrderToInvoiceCommand(request, GetUserId()),
            cancellationToken);
        return result.Match(value => Accepted(value), errors => Problem(errors));
    }

    #endregion

    #region Direct Stock Transfers

    /// <summary>
    /// Post a transfer on the request
    /// </summary>
    [HttpPost("transfers")]
    [Authorize(Roles = "Admin,ApiUser")]
    public async Task<IActionResult> CreateTransferDirect(
        [FromBody] CreateDesktopTransferRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new CreateTransferCommand(request), cancellationToken);
        return result.Match(
            value =>
            {
                if (value.WasQueued)
                {
                    value.StatusUrl = !string.IsNullOrWhiteSpace(value.QueueExternalReference)
                        ? Url.Action(nameof(GetTransferQueueStatus), new { externalReference = value.QueueExternalReference })
                        : null;
                    return Accepted(value);
                }

                return CreatedAtAction(nameof(GetTransfer), new { docEntry = value.Transfer?.DocEntry }, value);
            },
            errors => Problem(errors));
    }

    /// <summary>
    /// Validate before posting
    /// </summary>
    [HttpPost("transfers/validate")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> ValidateTransfer(
        [FromBody] CreateDesktopTransferRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new ValidateTransferCommand(request), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Transfer Retrieval

    /// <summary>
    /// One transfer
    /// </summary>
    [HttpGet("transfers/{docEntry:int}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransfer(int docEntry, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's transfers, the last 90 days unless fromDate / toDate say otherwise
    /// </summary>
    [HttpGet("transfers/warehouse/{warehouseCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransfersByWarehouse(
        string warehouseCode,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransfersByWarehouseQuery(warehouseCode, fromDate, toDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List a warehouse's transfers between two dates
    /// </summary>
    [HttpGet("transfers/warehouse/{warehouseCode}/date-range")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransfersByDateRange(
        string warehouseCode,
        [FromQuery] DateTime fromDate,
        [FromQuery] DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetTransfersByDateRangeQuery(warehouseCode, fromDate, toDate),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List a warehouse's transfers, paginated
    /// </summary>
    [HttpGet("transfers/warehouse/{warehouseCode}/paged")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetPagedTransfers(
        string warehouseCode,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetPagedTransfersQuery(warehouseCode, page, pageSize),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Transfer Requests (Approval Workflow)

    /// <summary>
    /// Raise a transfer request
    /// </summary>
    [HttpPost("transfer-requests")]
    [RequirePermission(Permission.TransferStock)]
    public async Task<IActionResult> CreateTransferRequest(
        [FromBody] CreateDesktopTransferRequestDto request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new CreateTransferRequestCommand(request, GetUserId()),
            cancellationToken);
        return result.Match(
            value => CreatedAtAction(nameof(GetTransferRequest), new { docEntry = value.DocEntry }, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The items a till may put on a transfer request
    /// </summary>
    /// <remarks>
    /// Every item the item master flags both <c>U_SalesItem = 'Yes'</c> and <c>U_VanSale = 'Yes'</c>, whether or not the asking shop holds
    /// any. A shop that has run out of an item is the shop that needs to ask for it, and the stock
    /// snapshot the till sells from does not list items it holds none of.
    /// </remarks>
    [HttpGet("transfer-requests/items")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferRequestItems(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferRequestItemsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One request
    /// </summary>
    [HttpGet("transfer-requests/{docEntry:int}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferRequest(int docEntry, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferRequestQuery(docEntry), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A warehouse's requests: those raised in the last 90 days (or since fromDate), and every one still open
    /// </summary>
    [HttpGet("transfer-requests/warehouse/{warehouseCode}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferRequestsByWarehouse(
        string warehouseCode,
        [FromQuery] DateTime? fromDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferRequestsByWarehouseQuery(warehouseCode, fromDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Requests, paginated
    /// </summary>
    [HttpGet("transfer-requests/paged")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetPagedTransferRequests(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPagedTransferRequestsQuery(page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Authorise and generate the transfer
    /// </summary>
    [HttpPost("transfer-requests/{docEntry:int}/convert")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    public async Task<IActionResult> ConvertTransferRequest(int docEntry, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new ConvertTransferRequestCommand(docEntry, userId.Value), cancellationToken);
        return result.Match(
            value => CreatedAtAction(nameof(GetTransfer), new { docEntry = value.Transfer?.DocEntry }, value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Close without converting
    /// </summary>
    [HttpPost("transfer-requests/{docEntry:int}/close")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    public async Task<IActionResult> CloseTransferRequest(int docEntry, CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(new CloseTransferRequestCommand(docEntry, userId.Value), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    #endregion

    #region Queued Inventory Transfers

    /// <summary>
    /// Queue a stock transfer for background posting to SAP
    /// </summary>
    [HttpPost("transfers/queued")]
    [Authorize(Roles = "Admin,ApiUser")]
    public async Task<IActionResult> CreateQueuedTransfer(
        [FromBody] CreateDesktopTransferRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new CreateQueuedTransferCommand(request, GetUserId()),
            cancellationToken);
        return result.Match(value => Accepted(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get a queued transfer's status by the caller's own reference
    /// </summary>
    [HttpGet("transfer-queue/{externalReference}")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferQueueStatus(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferQueueStatusQuery(externalReference), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// List transfers waiting to post to SAP
    /// </summary>
    [HttpGet("transfer-queue")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetPendingTransferQueue(
        [FromQuery] string? sourceSystem = null,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetPendingTransferQueueQuery(sourceSystem, limit), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Queued transfers needing a human look
    /// </summary>
    [HttpGet("transfer-queue/review")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransfersRequiringReview(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetTransfersRequiringReviewQuery(limit), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Transfer queue counts
    /// </summary>
    [HttpGet("transfer-queue/stats")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferQueueStats(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetTransferQueueStatsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Drop a queued transfer before it posts
    /// </summary>
    [HttpDelete("transfer-queue/{externalReference}")]
    [Authorize(Roles = "Admin,ApiUser")]
    public async Task<IActionResult> CancelQueuedTransfer(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        var result = await mediator.Send(new CancelQueuedTransferCommand(externalReference, userId), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Retry a queued transfer that failed to post
    /// </summary>
    [HttpPost("transfer-queue/{externalReference}/retry")]
    [Authorize(Roles = "Admin,ApiUser")]
    public async Task<IActionResult> RetryQueuedTransfer(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RetryQueuedTransferCommand(externalReference), cancellationToken);
        return result.Match(_ => Ok(new { message = "Transfer will be retried shortly", status = "Pending" }), errors => Problem(errors));
    }

    #endregion

    #region Daily Stock & Desktop Sales

    /// <summary>
    /// Get the list of warehouses the daily stock snapshot covers: the list saved from the Local stock
    /// page, or appsettings.json's until one is saved.
    /// </summary>
    [HttpGet("stock/monitored-warehouses")]
    public async Task<IActionResult> GetMonitoredWarehouses(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetMonitoredWarehousesQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Replaces the list of warehouses the daily stock snapshot covers. Takes effect on the next read: a
    /// warehouse added has no snapshot until the next fetch, or a refresh of that warehouse. Admin only:
    /// the list decides which warehouses every till can sell from.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpPut("stock/monitored-warehouses")]
    public async Task<IActionResult> UpdateMonitoredWarehouses(
        [FromBody] UpdateMonitoredWarehousesRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new UpdateMonitoredWarehousesCommand(userId.Value, await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken), request.Warehouses ?? []),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Manually trigger daily stock snapshot fetch from SAP.
    /// Runs in background — returns 202 Accepted immediately.
    /// </summary>
    [HttpPost("stock/fetch-daily")]
    [Authorize(Roles = "Admin,ApiUser,StockController,DepotController,WashBay")]
    [SapBackgroundWork]
    public IActionResult FetchDailyStock([FromBody] FetchDailyStockCommand? command)
    {
        var cmd = command ?? new FetchDailyStockCommand();

        _ = Task.Run(async () =>
        {
            // The request returns 202 immediately, so nobody is waiting on what follows. SAP
            // priority is an AsyncLocal and would otherwise flow in from the request that started
            // this; dropping it here means the endpoint's annotation is not the only thing
            // standing between a whole-warehouse stock fetch and the interactive reservation.
            using var background = SapRequestPriority.SuppressInteractive();
            using var scope = scopeFactory.CreateScope();
            var scopedMediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            try
            {
                await scopedMediator.Send(cmd, CancellationToken.None);
            }
            catch (Exception ex)
            {
                var logger = scope.ServiceProvider.GetRequiredService<ILogger<DesktopIntegrationController>>();
                logger.LogError(ex, "Background stock fetch failed");
            }
        });

        return Accepted(new { Message = "Stock fetch started", StartedAt = DateTime.UtcNow });
    }

    /// <summary>
    /// Bring one warehouse's stock back in step with SAP now — for a shop, stock received in SAP, such
    /// as a goods receipt PO, that the ledger was never told about; for a van, transfers made since
    /// its morning load.
    /// </summary>
    /// <remarks>
    /// Waits for the answer rather than returning 202: it is one warehouse, and the person who
    /// pressed the button needs to know whether anything changed. For a shop no movement or divergence
    /// row is written. A van is never set to SAP's figure: TransferEventListener is made to check SAP
    /// now and its transfer lines arrive through the webhook as usual. A warehouse that is not
    /// monitored, and one whose snapshot is still being fetched, are refused with 409. A snapshot that
    /// failed or was never fetched today is fetched from SAP again instead.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager,StockController,DepotController,WashBay")]
    [HttpPost("stock/{warehouseCode}/refresh")]
    [SapBackgroundWork]
    public async Task<IActionResult> RefreshWarehouseStock(
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RefreshWarehouseStockCommand(warehouseCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get local stock for a warehouse from today's snapshot (including transfer adjustments).
    /// </summary>
    [HttpGet("stock/{warehouseCode}/local")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetLocalStock(
        string warehouseCode,
        [FromQuery] DateTime? snapshotDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetLocalStockQuery(warehouseCode, snapshotDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The transfers the stock ledger applied to a warehouse between two snapshot days, one row per
    /// transfer line, with the document and the time each was applied.
    /// </summary>
    /// <remarks>
    /// The literal segment outranks <c>stock/{warehouseCode}/{itemCode}</c>, as <c>local</c> does.
    /// </remarks>
    [HttpGet("stock/{warehouseCode}/transfer-adjustments")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetTransferAdjustments(
        string warehouseCode,
        [FromQuery] DateTime fromDate,
        [FromQuery] DateTime toDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new GetTransferAdjustmentsQuery(warehouseCode, fromDate, toDate),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The units credit notes put back on a warehouse's stock ledger between two ledger days, one row
    /// per item of each credit, with the credit, the sale it reverses and the time it was returned.
    /// </summary>
    /// <remarks>
    /// The literal segment outranks <c>stock/{warehouseCode}/{itemCode}</c>, as <c>local</c> does.
    /// </remarks>
    [HttpGet("stock/{warehouseCode}/credit-returns")]
    [RequirePermission(Permission.ViewStock, Permission.ViewInventory)]
    public async Task<IActionResult> GetCreditReturns(
        string warehouseCode,
        [FromQuery] DateTime fromDate,
        [FromQuery] DateTime toDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new GetCreditReturnsQuery(warehouseCode, fromDate, toDate),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// What every sellable item is taxed at, for a till that prices its own basket.
    /// </summary>
    /// <remarks>
    /// The till shows a price with VAT on it and prints a receipt with VAT on it before the platform
    /// has seen the sale, so it needs the answer <see cref="CreateDesktopSaleHandler"/> will reach —
    /// and needs it offline. It held its own hard-coded list of exempt item codes until this existed,
    /// and that list did not match the item master: items SAP rates at zero were charged 15.5% at the
    /// counter and billed at zero on the invoice.
    ///
    /// <para>
    /// The whole catalogue rather than one warehouse's, because the item master is not scoped to a
    /// warehouse and a till sells from history as well as from stock — a receipt reprinted for an
    /// item the shop no longer carries still has to say the VAT it charged that day.
    /// </para>
    /// </remarks>
    [HttpGet("tax/item-rates")]
    public async Task<IActionResult> GetItemTaxRates(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetItemTaxRatesQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The vendors this account may invoice, for a cart-vendor till.
    /// </summary>
    /// <remarks>
    /// Takes no business partner and accepts none. <c>GET /api/route-customers</c> filters on a code
    /// the caller supplies and answers with every route's customers when none is given — right for an
    /// administrator, wrong for a till, which would then be trusted to scope itself correctly against
    /// a list it could just as easily ask for in full.
    ///
    /// This reads the code off the account through the same resolver the sale uses, so the list an
    /// operator picks from and the set <c>CreateDesktopSale</c> will accept are one filter over one
    /// value. Like the sale, it needs a real user rather than the loose claim read: an API key carries
    /// no selling account.
    /// </remarks>
    [HttpGet("vendors")]
    public async Task<IActionResult> GetVendors(CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetVendorsForAccountQuery(userId.Value), cancellationToken);

        return result.Match(Ok, Problem);
    }

    /// <summary>
    /// Adds a vendor to the depot this cart-vendor account sells on.
    /// </summary>
    /// <remarks>
    /// Not gated on <c>customers.create</c>, which a cart vendor deliberately lacks: that permission also
    /// opens the administrative routes that name a depot in the request. This one takes the depot off the
    /// account, the way <see cref="GetVendors"/> does, and refuses any account that is not a cart vendor
    /// on a recognised depot. The code follows the depot's VMB/VMP/VMM convention — issued when left
    /// blank, refused when it does not fit — through the same handler the Vending page uses. The role
    /// gate says the same thing before the handler does.
    /// </remarks>
    [HttpPost("vendors")]
    [Authorize(Roles = "CartVendor")]
    public async Task<IActionResult> CreateVendor(
        [FromBody] CreateDesktopVendorRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new CreateVendorForAccountCommand(request, userId.Value), cancellationToken);

        return result.Match(
            created => StatusCode(StatusCodes.Status201Created, created),
            Problem);
    }

    /// <summary>
    /// Create a desktop sale — validates against local stock, deducts quantities, and fiscalizes immediately.
    /// </summary>
    /// <remarks>
    /// The customer, warehouse and cost centre come from the signed-in account, not the body, so this
    /// needs a real user rather than the loose claim read the other actions use: an API key carries no
    /// user identity and cannot be attributed to a selling account.
    ///
    /// Gated on the roles that can hold a selling account rather than on invoices.create: the till signs
    /// in ADR accounts as well as till operators and cart vendors, and ADR holds no invoices.create.
    /// Under "ApiAccess" alone any staff login could ring up a sale.
    /// </remarks>
    [HttpPost("sales")]
    [Authorize(Roles = "Admin,ApiUser,TillOperator,CartVendor,Cashier,ADR,Sales")]
    public async Task<IActionResult> CreateDesktopSale(
        [FromBody] CreateDesktopSaleRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new CreateDesktopSaleCommand(request, userId.Value), cancellationToken);

        // 201 only for a sale this request actually made. A reference that already had one is
        // answered 200 with that sale, so a client can tell "I sold this" from "you were shown an
        // earlier one" — which, while both were 201, no client could do at all.
        //
        // The location names the warehouse the sale actually drew from, which is the account's — the
        // body's value may have been absent, and is refused outright if it disagreed.
        return result.Match(
            value => value.WasExisting
                ? Ok(value.Sale)
                : CreatedAtAction(
                    nameof(GetLocalStock),
                    new { warehouseCode = value.Sale.WarehouseCode },
                    value.Sale),
            errors => Problem(errors));
    }

    /// <summary>
    /// List desktop sales with optional filters.
    /// </summary>
    /// <remarks>
    /// <paramref name="sourceSystem"/> omitted is the default scope, not every row: shop till and vending
    /// sales. Van sales are left out, both the offline uploads and the signed-receipt carriers written for
    /// online ones — they are listed under van sales. Pass <c>KefalosVanSales</c> or
    /// <c>KefalosVanSalesOnline</c> to list exactly that source.
    ///
    /// <paramref name="warehouseCode"/> is a filter, not a choice of whose money to read. An account
    /// assigned to a shop is confined to that shop's warehouse and naming another is refused; only the
    /// console and integration roles read across every shop. This needs a real user rather than the
    /// loose claim read elsewhere on this controller — an API key carries no account to scope by.
    ///
    /// <para>
    /// <paramref name="warehouses"/>, <paramref name="consolidationStatuses"/> and
    /// <paramref name="sourceSystems"/> are the repeatable forms of the three singular filters above
    /// them — <c>?warehouses=KEFSHOP&amp;warehouses=KEFWH2</c> — for a console whose controls are rows
    /// of chips. A request may use either form or both; they are the same filter and are combined.
    /// </para>
    ///
    /// <para>
    /// <paramref name="currencies"/> is repeatable too. <c>ZWG</c> and <c>ZiG</c> are one currency here:
    /// naming either lists the sales stored under both.
    /// </para>
    ///
    /// <para>
    /// <paramref name="includeFacets"/> adds, per filter group, what each value would return if it were
    /// the one selected, and the count this period holds unfiltered. Off by default: it is six extra
    /// grouped counts, which a console's filter panel needs and a polling till does not.
    /// </para>
    /// </remarks>
    [HttpGet("sales")]
    public async Task<IActionResult> GetDesktopSales(
        [FromQuery] string? warehouseCode,
        [FromQuery] string? cardCode,
        [FromQuery] string? consolidationStatus,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? sourceSystem = null,
        [FromQuery] string? search = null,
        [FromQuery] string[]? warehouses = null,
        [FromQuery] string[]? consolidationStatuses = null,
        [FromQuery] string[]? fiscalizationStatuses = null,
        [FromQuery] string[]? paymentMethods = null,
        [FromQuery] string[]? sourceSystems = null,
        [FromQuery] string[]? currencies = null,
        [FromQuery] decimal? minTotal = null,
        [FromQuery] decimal? maxTotal = null,
        [FromQuery] string? paymentDifference = null,
        [FromQuery] string? sort = null,
        [FromQuery] bool includeFacets = false,
        CancellationToken cancellationToken = default)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetDesktopSalesQuery(
                userId.Value, warehouseCode, cardCode, consolidationStatus, fromDate, toDate, page, pageSize,
                sourceSystem, search,
                warehouses, consolidationStatuses, fiscalizationStatuses, paymentMethods, sourceSystems, currencies,
                minTotal, maxTotal, paymentDifference, sort, includeFacets),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Post one held sale to SAP now, instead of waiting for the pass that would.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Gated like the consolidation below, and for the same reason: the class-level "ApiAccess"
    /// policy admits every staff role, and this creates an A/R invoice. It is additionally scoped to
    /// the caller's own shop inside the handler, so a shop-scoped cashier cannot post another shop's
    /// takings.
    /// </para>
    /// <para>
    /// Safe to send twice. The handler claims the sale before anything reaches SAP, so a repeat is
    /// answered with the invoice the first attempt created rather than raising a second — see
    /// <c>IDesktopSalePostGuard</c>. The route is registered in
    /// <see cref="Middleware.IdempotencyMiddleware"/>'s handler-owned set so that a client which does
    /// send an <c>Idempotency-Key</c> gets that answer rather than the middleware's bare message.
    /// </para>
    /// <para>
    /// <c>?withoutReceipt=true</c> is the Admin's fiscal outage override: it posts a till or vending
    /// sale that has no fiscal receipt yet and leaves the receipt to the sweep. The handler judges the
    /// caller's own account, because the request's roles include the API key's.
    /// </para>
    /// </remarks>
    [Authorize(Roles = "Admin,Cashier,ApiUser")]
    [HttpPost("sales/{externalReference}/post")]
    public async Task<IActionResult> PostDesktopSaleToSap(
        string externalReference,
        [FromQuery] bool withoutReceipt,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new PostDesktopSaleToSapCommand(userId.Value, externalReference, withoutReceipt), cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Ask the fiscal device to sign a sale whose fiscalisation failed, now, instead of waiting for the sweep.
    /// </summary>
    /// <remarks>
    /// Gated and shop-scoped like the post above. Safe to send twice: the device is asked for an existing
    /// receipt before anything is submitted, and the submission carries the sale's one invoice number, so
    /// a repeat adopts the receipt the first created rather than signing a second.
    /// </remarks>
    [Authorize(Roles = "Admin,Cashier,ApiUser")]
    [HttpPost("sales/{externalReference}/fiscalise")]
    public async Task<IActionResult> RetryDesktopSaleFiscalisation(
        string externalReference,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new RetryDesktopSaleFiscalisationCommand(userId.Value, externalReference), cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Post a chosen set of held sales to SAP, one invoice each.
    /// </summary>
    /// <remarks>
    /// Answers 200 with a row per sale rather than failing on the first refusal: each sale becomes
    /// its own SAP document, so there is nothing to roll back and an all-or-nothing status could only
    /// misdescribe what happened. A caller reads the outcomes.
    /// </remarks>
    [Authorize(Roles = "Admin,Cashier,ApiUser")]
    [HttpPost("sales/post-batch")]
    public async Task<IActionResult> PostDesktopSalesToSap(
        [FromBody] PostDesktopSalesRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new PostDesktopSalesToSapCommand(userId.Value, request.ExternalReferenceIds ?? [], request.WithoutReceipt),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Manually trigger end-of-day consolidation — consolidates sales per BP and posts to SAP.
    /// </summary>
    /// <remarks>
    /// Gated for the same reason the sales list is scoped: the class-level "ApiAccess" policy admits
    /// every staff role, so without this a merchandiser or a driver could post the day's invoices to
    /// SAP. This one writes, which makes it the worse of the pair — the read at least changed nothing.
    /// The till never calls it; the only caller is the desktop sales console.
    /// </remarks>
    [Authorize(Roles = "Admin,Cashier,ApiUser")]
    [HttpPost("end-of-day/consolidate")]
    public async Task<IActionResult> ConsolidateDailySales(
        [FromBody] ConsolidateDailySalesCommand? command,
        CancellationToken cancellationToken)
    {
        var cmd = command ?? new ConsolidateDailySalesCommand();
        var result = await mediator.Send(cmd, cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get end-of-day sales report with consolidation status, fiscal receipts, and payment matching.
    /// </summary>
    /// <remarks>
    /// A whole-business report rather than a per-shop one, so it takes a role gate rather than the
    /// warehouse scope the sales list uses. Not left on "ApiAccess" alone, which every staff role
    /// satisfies.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager,Cashier,ApiUser")]
    [HttpGet("end-of-day/report")]
    public async Task<IActionResult> GetEndOfDayReport(
        [FromQuery] DateTime? reportDate,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GenerateEndOfDayReportQuery(reportDate), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// A period's till takings broken down by payment method, day, hour, shop, source, operator and item.
    /// </summary>
    /// <remarks>
    /// Role-gated like the report above and warehouse-scoped like the sales list: a caller confined to a
    /// shop is narrowed to it, and naming another shop's warehouse is refused. The period is inclusive
    /// business dates, at most a year, defaulting to today. <c>paymentMethod</c> confines every figure to one
    /// tender, and each currency also states the same number of days just before. Van sales are left out
    /// unless <c>sourceSystem</c> names one of their sources: they are analysed at
    /// <c>api/van-sales/sales-analysis</c>. <c>includeMargin</c> adds SAP's booked gross profit to every
    /// item, and so reads SAP; without it the analysis is local only.
    /// </remarks>
    // ShopStock reads one business partner's sales here, pinned to it by the handler (ResolveForPartnerReads).
    [Authorize(Roles = "Admin,Manager,Cashier,ApiUser,ShopStock")]
    [HttpGet("sales/analysis")]
    public async Task<IActionResult> GetDesktopSalesAnalysis(
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? warehouseCode,
        [FromQuery] string? sourceSystem,
        [FromQuery] string? paymentMethod,
        [FromQuery] string? cardCode,
        CancellationToken cancellationToken,
        [FromQuery] bool includeMargin = false)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetDesktopSalesAnalysisQuery(
                userId.Value, fromDate, toDate, warehouseCode, sourceSystem, paymentMethod, CardCode: cardCode,
                IncludeMargin: includeMargin),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Two calendar months of shop and vending sales side by side, by place, tender and item, for the
    /// month-on-month report. Months are passed as yyyy-MM (any day of the month also works).
    /// </summary>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("sales/month-on-month")]
    public async Task<IActionResult> GetCounterMonthOnMonth(
        [FromQuery] DateTime previousMonth,
        [FromQuery] DateTime currentMonth,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetCounterMonthOnMonthQuery(userId.Value, previousMonth, currentMonth), cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The management sales report: a period against the one before it by channel, depot, vendor, cost
    /// centre, operator, payment method and item, with SAP's booked margin and posting and fiscal health.
    /// </summary>
    /// <remarks>
    /// Scoped exactly as the analysis above is, so the two reports read the same sales. Not ApiUser: this
    /// report reads SAP for cost, and nothing machine-to-machine needs a management summary.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("sales/management-report")]
    public async Task<IActionResult> GetManagementSalesReport(
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? warehouseCode,
        [FromQuery] string? sourceSystem,
        [FromQuery] string? cardCode,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetManagementSalesReportQuery(userId.Value, fromDate, toDate, warehouseCode, sourceSystem, cardCode),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One item from the management sales report, taken apart by shop or depot, vendor, channel, operator
    /// and day, with its price and SAP margin. Same scope, period and channel filter as the report.
    /// </summary>
    /// <remarks>
    /// <c>business</c> — shops or vending, the <c>business</c> on the report's item row — confines it to that
    /// line of business, so an item both sell is taken apart for the one whose row was opened.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("sales/management-report/item")]
    public async Task<IActionResult> GetManagementItemAnalysis(
        [FromQuery] string itemCode,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? warehouseCode,
        [FromQuery] string? sourceSystem,
        [FromQuery] string? cardCode,
        [FromQuery] string? business,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetManagementItemAnalysisQuery(userId.Value, itemCode, fromDate, toDate, warehouseCode, sourceSystem, cardCode, business),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The desktop sales business review: the analysis and the management report for one period read
    /// together, per shop, with the findings they add up to.
    /// </summary>
    /// <remarks>
    /// Scoped and role-gated exactly as the management report, which it reads.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("sales/review")]
    public async Task<IActionResult> GetDesktopSalesReview(
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? warehouseCode,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetDesktopSalesReviewQuery(userId.Value, fromDate, toDate, warehouseCode),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The desktop sales business review as a PDF, for printing or sending on.
    /// </summary>
    [Authorize(Roles = "Admin,Manager,Cashier")]
    [HttpGet("sales/review/pdf")]
    public async Task<IActionResult> GetDesktopSalesReviewPdf(
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? warehouseCode,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new GetDesktopSalesReviewPdfQuery(userId.Value, fromDate, toDate, warehouseCode),
            cancellationToken);

        return result.Match(value => File(value.Content, "application/pdf", value.FileName), errors => Problem(errors));
    }

    /// <summary>
    /// When the business review is emailed, to whom, and which admin it is read as.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpGet("sales/review/schedule")]
    public async Task<IActionResult> GetDesktopSalesReviewSchedule(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetDesktopSalesReviewScheduleQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Switches the weekly and monthly review emails on or off and sets who receives them. The admin
    /// saving becomes the account the scheduled review is read as.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpPut("sales/review/schedule")]
    public async Task<IActionResult> UpdateDesktopSalesReviewSchedule(
        [FromBody] UpdateDesktopSalesReviewScheduleRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new UpdateDesktopSalesReviewScheduleCommand(
                userId.Value, await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken), request.WeeklyEnabled, request.MonthlyEnabled, request.Recipients ?? []),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// How a till may take payment: whether a sale may be split across several tenders
    /// (<c>DesktopSales:SplitPaymentsEnabled</c>), the most payments one sale may carry, and the tenders.
    /// </summary>
    /// <remarks>
    /// The roles that may post a sale, since only a till that sells needs to know. A till asks before it
    /// offers a split payment: while the answer is false, a sale sent with <c>payments</c> is refused.
    /// </remarks>
    [HttpGet("sales/payment-options")]
    [Authorize(Roles = "Admin,ApiUser,TillOperator,CartVendor,Cashier,ADR,Sales")]
    public async Task<IActionResult> GetSalePaymentOptions(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetSalePaymentOptionsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Whether a till may choose the date its sale is posted to SAP under. Read by every till, so any
    /// signed-in account may ask; only an admin may change it. <c>allowCustomPostingDate</c> answers for the
    /// caller's own business partner; <c>enabled</c> and <c>businessPartnerCodes</c> are the setting as saved.
    /// </summary>
    [HttpGet("sales/posting-date-policy")]
    public async Task<IActionResult> GetPostingDatePolicy(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPostingDatePolicyQuery(UserClaimReader.GetUserId(User)), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Lets tills choose a sale's SAP posting date (posting, due and document date), or stops them. Off,
    /// a sale posts on the day it was rung up and a till asking for another day is refused. On, it covers
    /// the tills of the business partners listed, or of every partner when the list is empty.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpPut("sales/posting-date-policy")]
    public async Task<IActionResult> UpdatePostingDatePolicy(
        [FromBody] UpdatePostingDatePolicyRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new UpdatePostingDatePolicyCommand(userId.Value, await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken), request.AllowCustomPostingDate, request.BusinessPartnerCodes),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Emails the business review now, read under the sender's own scope — the last complete week or
    /// month, or a custom period — to the people named, or to the schedule's list.
    /// </summary>
    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("sales/review/email")]
    public async Task<IActionResult> SendDesktopSalesReviewEmail(
        [FromBody] SendDesktopSalesReviewEmailRequest request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
            return Unauthorized();

        var result = await mediator.Send(
            new SendDesktopSalesReviewEmailCommand(
                request.Cadence?.Trim().ToLowerInvariant() ?? string.Empty,
                Scheduled: false,
                userId.Value,
                await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken),
                request.FromDate,
                request.ToDate,
                request.Recipients),
            cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Manually trigger end-of-day report email.
    /// </summary>
    /// <remarks>
    /// Narrower than the two above: this both consolidates and sends the day's takings to the
    /// configured recipients, and no page calls it — it is an operator's manual lever, so it stays
    /// with the people who own the day's close.
    /// </remarks>
    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("end-of-day/email-report")]
    public async Task<IActionResult> EmailEndOfDayReport(
        [FromQuery] DateTime? reportDate,
        CancellationToken cancellationToken)
    {
        var consolidationService = HttpContext.RequestServices.GetRequiredService<EndOfDayConsolidationService>();
        await consolidationService.RunConsolidationAndReportAsync(cancellationToken);
        return Ok(new { message = "End-of-day consolidation and report email triggered" });
    }

    /// <summary>
    /// How TransferEventListener is doing: whether it is still reading SAP, what it has seen since it
    /// started, and which warehouses it watches.
    /// </summary>
    /// <remarks>
    /// The counterpart to the webhook in DesktopIntegrationCallbacksController. Until this route existed
    /// the relationship ran one way only, so a listener that had stopped reading SAP was indistinguishable from an afternoon with
    /// no transfers in it — while every transfer made in the meantime was missing from the day's
    /// snapshot.
    ///
    /// Answers 200 with <c>reachable: false</c> when the listener is down, rather than failing: that
    /// is the answer, and it is the one worth showing.
    ///
    /// Admin only: watching an integration is administering the system, not running the business.
    /// </remarks>
    [Authorize(Roles = "Admin")]
    [HttpGet("transfer-listener/status")]
    public async Task<IActionResult> GetTransferListenerStatus(
        [FromQuery] int recentDocumentCount = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetTransferListenerStatusQuery(recentDocumentCount), cancellationToken);

        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Makes TransferEventListener poll SAP now instead of waiting for its next cycle.
    /// </summary>
    /// <remarks>
    /// A write on the listener: it advances the poll window, marks documents processed and delivers
    /// webhooks for anything new. Safe to repeat — a second pass finds those documents already
    /// processed — but it stays with the administrator, who would be reconciling a stalled poll.
    /// </remarks>
    [Authorize(Roles = "Admin")]
    [HttpPost("transfer-listener/check-now")]
    public async Task<IActionResult> TriggerTransferListenerCheck(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new TriggerTransferListenerCheckCommand(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion

    #region Prices

    /// <summary>
    /// Get available price lists from SAP.
    /// </summary>
    [HttpGet("prices/pricelists")]
    [RequirePermission(Permission.ViewProducts)]
    public async Task<IActionResult> GetPriceLists(
        [FromQuery] bool? forceRefresh = null,
        CancellationToken cancellationToken = default)
    {
        if (forceRefresh == true)
        {
            return BadRequest(new
            {
                Message = "Price lists are served from the local database. Use POST api/DesktopIntegration/prices/sync to refresh local price data from SAP."
            });
        }

        var result = await mediator.Send(new GetPriceListsQuery(false), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync the price lists from SAP
    /// </summary>
    [HttpPost("prices/pricelists/sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncPriceLists(CancellationToken cancellationToken = default)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var result = await mediator.Send(new SyncPriceCatalogCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync item prices from SAP
    /// </summary>
    [HttpPost("prices/sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncPriceCatalog(CancellationToken cancellationToken = default)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var result = await mediator.Send(new SyncPriceCatalogCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync the special prices from SAP
    /// </summary>
    /// <remarks>
    /// Apart from the catalogue sync above, which leaves special prices alone: there are far fewer of
    /// them, so they can be refreshed without walking every price list.
    /// </remarks>
    [HttpPost("prices/special-prices/sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncSpecialPrices(CancellationToken cancellationToken = default)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var result = await mediator.Send(new SyncSpecialPricesCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get all item prices for a given price list number.
    /// Uses the cached sync path. Use the sync endpoint for explicit refreshes.
    /// </summary>
    [HttpGet("prices/pricelists/{priceListNum:int}")]
    [RequirePermission(Permission.ViewProducts)]
    public async Task<IActionResult> GetPricesByPriceList(
        int priceListNum,
        [FromQuery] bool? forceRefresh = null,
        CancellationToken cancellationToken = default)
    {
        if (forceRefresh == true)
        {
            return BadRequest(new
            {
                Message = $"Prices are served from the local database. Use POST api/DesktopIntegration/prices/pricelists/{priceListNum}/sync or POST api/DesktopIntegration/prices/sync to refresh from SAP."
            });
        }

        var result = await mediator.Send(new GetPricesByPriceListQuery(priceListNum, false), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync one price list's item prices from SAP
    /// </summary>
    [HttpPost("prices/pricelists/{priceListNum:int}/sync")]
    [RequirePermission(Permission.ManageSync)]
    public async Task<IActionResult> SyncPricesByPriceList(
        int priceListNum,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new SyncItemPricesForPriceListCommand(priceListNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get the price for a single item from a specific price list.
    /// </summary>
    [HttpGet("prices/pricelists/{priceListNum:int}/items/{itemCode}")]
    [RequirePermission(Permission.ViewProducts)]
    public async Task<IActionResult> GetItemPriceFromList(
        int priceListNum,
        string itemCode,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetItemPriceFromListQuery(priceListNum, itemCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get item prices for a business partner — uses BP's default price list with special price overrides.
    /// </summary>
    /// <remarks>
    /// Answered from the local price catalogue, never from SAP. Only tills call this route, whole
    /// catalogue at a time, every time the products screen opens. Asked live, SAP's whole-list read
    /// ran past the 3-second live budget on 120 of 164 till calls logged 2026-09-08 to 09-13, so the
    /// till waited three seconds and was then answered from the catalogue anyway. The catalogue is
    /// also where <c>CreateInvoiceHandler</c> takes the price it charges, so this is the figure the
    /// invoice will carry rather than a live one that can disagree with it. A price change reaches
    /// the till only when the catalogue is next synced: from Web → Settings → Data Sync, or
    /// <c>prices/sync</c> for list prices and <c>prices/special-prices/sync</c> for special prices.
    /// Nothing syncs either on a schedule.
    /// </remarks>
    [HttpGet("prices/business-partner/{cardCode}")]
    [RequirePermission(Permission.ViewProducts)]
    public async Task<IActionResult> GetPricesByBusinessPartner(
        string cardCode,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetPricesByBusinessPartnerQuery(cardCode, ForceRefresh: false, UseLivePricing: false),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    #endregion
}
