using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ShopInventory.Models.Entities;

namespace ShopInventory.DTOs;

#region Sales Order DTOs

/// <summary>
/// DTO for Sales Order response
/// </summary>
public class SalesOrderDto
{
    public int Id { get; set; }
    public int? SAPDocEntry { get; set; }
    public int? SAPDocNum { get; set; }
    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }
    public DateTime? DeliveryDate { get; set; }
    public string CardCode { get; set; } = null!;
    public string? CardName { get; set; }
    public string? CustomerRefNo { get; set; }
    public SalesOrderStatus Status { get; set; }
    public string StatusName => Status.ToString();
    public string? Comments { get; set; }
    public int? SalesPersonCode { get; set; }
    public string? SalesPersonName { get; set; }
    public string? Currency { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal SubTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DocTotal { get; set; }
    public string? ShipToAddress { get; set; }
    public string? BillToAddress { get; set; }
    public string? WarehouseCode { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public string? CreatedByUserName { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public string? ApprovedByUserName { get; set; }
    public DateTime? ApprovedDate { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int? InvoiceId { get; set; }
    public int? InvoiceSapDocNum { get; set; }
    public bool IsSynced { get; set; }
    public string? SyncError { get; set; }

    /// <summary>
    /// When the order was approved and queued for its post to SAP; null when no post is waiting.
    /// The order stays Draft or Pending until SAP has it.
    /// </summary>
    public DateTime? SapPostRequestedAt { get; set; }

    /// <summary>Whether the order is approved and waiting for, or in, its post to SAP.</summary>
    public bool IsPostingToSap => SapPostRequestedAt.HasValue;

    public SalesOrderSource Source { get; set; }
    public string? MerchandiserNotes { get; set; }
    public string? DeviceInfo { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public string? ClientRequestId { get; set; }
    public string? RowVersion { get; set; }
    public List<SalesOrderLineDto> Lines { get; set; } = new();
}

/// <summary>
/// DTO for Sales Order Line
/// </summary>
public class SalesOrderLineDto
{
    public int Id { get; set; }
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = null!;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal QuantityFulfilled { get; set; }
    public decimal QuantityRemaining => Quantity - QuantityFulfilled;
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal TaxPercent { get; set; }
    public decimal LineTotal { get; set; }
    public string? WarehouseCode { get; set; }
    public string? UoMCode { get; set; }
    public string? BatchNumber { get; set; }
    public string? CostCentreCode { get; set; }
}

/// <summary>
/// Request to create a sales order
/// </summary>
public class CreateSalesOrderRequest
{
    public DateTime? DeliveryDate { get; set; }

    [Required(ErrorMessage = "Customer code is required")]
    public string CardCode { get; set; } = null!;

    public string? CardName { get; set; }

    /// <summary>
    /// The route customer a van took this order from. <see cref="CardCode"/> is the van's own business
    /// partner on those orders, so it cannot say who ordered.
    ///
    /// <c>[JsonIgnore]</c>: set in-process by <c>CreateVanSalesSalesOrderHandler</c> from a customer
    /// it has already checked the van is assigned to. Nothing downstream re-validates them, so a value
    /// bound from a request body would be an unchecked claim about who ordered.
    /// </summary>
    [JsonIgnore]
    public int? RouteCustomerId { get; set; }

    [JsonIgnore]
    [MaxLength(50)]
    public string? RouteCustomerCode { get; set; }

    [JsonIgnore]
    [MaxLength(200)]
    public string? RouteCustomerName { get; set; }

    /// <summary>
    /// Approve and post the order to SAP as soon as post-save pricing has run, instead of waiting for
    /// someone to approve it on the web. Van sales orders only, so the invoice the van later raises
    /// against the order has a SAP document to link to.
    ///
    /// <c>[JsonIgnore]</c> for the same reason as the route customer fields: bound from a request body
    /// it would let any caller skip approval.
    /// </summary>
    [JsonIgnore]
    public bool AutoPostToSap { get; set; }

    public string? CustomerRefNo { get; set; }
    public string? Comments { get; set; }
    public int? SalesPersonCode { get; set; }
    public string? SalesPersonName { get; set; }
    [Required(ErrorMessage = "Currency is required")]
    public string? Currency { get; set; }
    public decimal DiscountPercent { get; set; }
    public string? ShipToAddress { get; set; }
    public string? BillToAddress { get; set; }
    public string? WarehouseCode { get; set; }
    public SalesOrderSource Source { get; set; } = SalesOrderSource.Web;
    [MaxLength(100, ErrorMessage = "Client request ID must not exceed 100 characters")]
    public string? ClientRequestId { get; set; }
    public string? MerchandiserNotes { get; set; }
    public string? DeviceInfo { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public string? RowVersion { get; set; }

    [Required(ErrorMessage = "At least one line item is required")]
    [MinLength(1, ErrorMessage = "At least one line item is required")]
    public List<CreateSalesOrderLineRequest> Lines { get; set; } = new();
}

/// <summary>
/// Request to create a sales order line
/// </summary>
public class CreateSalesOrderLineRequest
{
    [Required(ErrorMessage = "Item code is required")]
    public string ItemCode { get; set; } = null!;

    public string? ItemDescription { get; set; }

    [Range(0.0001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    [Range(0, double.MaxValue, ErrorMessage = "Unit price cannot be negative")]
    public decimal UnitPrice { get; set; }

    public decimal DiscountPercent { get; set; }
    public decimal TaxPercent { get; set; }
    public string? WarehouseCode { get; set; }
    public string? UoMCode { get; set; }
    public string? BatchNumber { get; set; }
    public string? CostCentreCode { get; set; }
}

/// <summary>
/// Request to update sales order status
/// </summary>
public class UpdateSalesOrderStatusRequest
{
    [Required]
    public SalesOrderStatus Status { get; set; }

    public string? Comments { get; set; }
}

/// <summary>
/// Sales order list response
/// </summary>
public class SalesOrderListResponseDto
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public List<SalesOrderDto> Orders { get; set; } = new();

    /// <summary>All-time counts, when the request asked for them with <c>includeSummary</c>.</summary>
    public SalesOrderListSummaryDto? Summary { get; set; }
}

/// <summary>
/// All-time counts for a sales order list's source and view, by the status the list shows.
/// </summary>
public class SalesOrderListSummaryDto
{
    public int Total { get; set; }
    public int Draft { get; set; }

    /// <summary>Pending, including approved orders that have not reached SAP, as the list shows them.</summary>
    public int Pending { get; set; }

    /// <summary>Approved and posted to SAP.</summary>
    public int Approved { get; set; }

    /// <summary>When the longest-waiting pending order arrived, or null when none is pending.</summary>
    public DateTime? OldestPendingCreatedAt { get; set; }

    /// <summary>Every currency the orders use, for the list's currency filter.</summary>
    public List<string> Currencies { get; set; } = [];

    /// <summary>Every status the orders show, for the list's status tabs.</summary>
    public List<SalesOrderStatus> Statuses { get; set; } = [];
}

#endregion

#region Credit Note DTOs

/// <summary>
/// DTO for Credit Note response
/// </summary>
public class CreditNoteDto
{
    public int Id { get; set; }
    public int? SAPDocEntry { get; set; }
    public int? SAPDocNum { get; set; }
    public string CreditNoteNumber { get; set; } = null!;
    public DateTime CreditNoteDate { get; set; }
    public string CardCode { get; set; } = null!;
    public string? CardName { get; set; }
    public CreditNoteType Type { get; set; }
    public string TypeName => Type.ToString();
    public CreditNoteStatus Status { get; set; }
    public string StatusName => Status.ToString();
    public int? OriginalInvoiceId { get; set; }
    public int? OriginalInvoiceDocEntry { get; set; }
    public int? OriginalInvoiceSAPDocEntry { get; set; }
    public int? OriginalInvoiceSAPDocNum { get; set; }
    public string? Reason { get; set; }
    public string? Comments { get; set; }
    public string? Currency { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal SubTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal DocTotal { get; set; }
    public decimal AppliedAmount { get; set; }
    public decimal Balance { get; set; }
    public bool RestockItems { get; set; }
    public string? RestockWarehouseCode { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public string? CreatedByUserName { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public string? ApprovedByUserName { get; set; }
    public DateTime? ApprovedDate { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool IsSynced { get; set; }
    public bool? IsFiscalized { get; set; }
    public string FiscalizationStatus { get; set; } = "Unknown";

    /// <summary>
    /// The ZIMRA verification QR the device returned for this credit note's receipt.
    /// </summary>
    /// <remarks>
    /// Carried for the same reason <see cref="InvoiceDto.FiscalQrCode"/> is: the code is the only
    /// thing on the document a customer can check for themselves, and a credit note is the document
    /// most likely to be questioned. The fiscal transaction row has held it all along — the
    /// projector simply had nowhere to put it, so the credit note pages could show that a receipt
    /// existed but not the receipt.
    /// </remarks>
    public string? FiscalQrCode { get; set; }

    public int? FiscalReceiptGlobalNo { get; set; }
    public string? FiscalVerificationCode { get; set; }
    public string? FiscalDeviceId { get; set; }
    public string? FiscalDay { get; set; }
    public DateTime? FiscalizedAtUtc { get; set; }

    /// <summary>
    /// Why the credit note was not fiscalised when it was created, in a sentence for the person who raised it:
    /// the fiscalisation platform's own <c>userMessage</c> when it refused it ("The note credits more than is
    /// left on its invoice..."). Null when it was fiscalised, and on every read but the create's answer.
    /// </summary>
    /// <remarks>
    /// The credit note is in SAP either way. The full detail is in the log and the Exception Center incident.
    /// </remarks>
    public string? FiscalisationRefusal { get; set; }

    /// <summary>The platform's error code for that refusal (RCPT035, say), when it gave one.</summary>
    public string? FiscalisationErrorCode { get; set; }

    public List<CreditNoteLineDto> Lines { get; set; } = new();
}

/// <summary>
/// DTO for Credit Note Line
/// </summary>
public class CreditNoteLineDto
{
    public int Id { get; set; }
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = null!;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal TaxPercent { get; set; }
    public string? TaxCode { get; set; }
    public decimal LineTotal { get; set; }
    public string? WarehouseCode { get; set; }
    public string? ReturnReason { get; set; }
    public string? BatchNumber { get; set; }
    public bool IsRestocked { get; set; }
}

/// <summary>
/// Request to create a credit note
/// </summary>
public class CreateCreditNoteRequest
{
    [Required(ErrorMessage = "Customer code is required")]
    public string CardCode { get; set; } = null!;

    public string? CardName { get; set; }

    public CreditNoteType Type { get; set; } = CreditNoteType.Return;

    /// <summary>
    /// Local database Invoice ID (nullable - may not exist locally)
    /// </summary>
    public int? OriginalInvoiceId { get; set; }

    /// <summary>
    /// SAP DocEntry of the original invoice
    /// </summary>
    public int? OriginalInvoiceDocEntry { get; set; }

    /// <summary>
    /// SAP DocNum of the original invoice, when the service has already read it.
    /// </summary>
    /// <remarks>
    /// Server-set and never bound, like <see cref="SapReference"/>: it decides which fiscal receipt the
    /// credit note reverses, so a caller must not be able to point it at another. Absent, the service
    /// reads it from SAP by <see cref="OriginalInvoiceDocEntry"/>.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? OriginalInvoiceDocNum { get; set; }

    [Required(ErrorMessage = "Reason is required")]
    public string Reason { get; set; } = null!;

    public string? Comments { get; set; }
    public string? Currency { get; set; } = "USD";
    public bool RestockItems { get; set; } = true;
    public string? RestockWarehouseCode { get; set; }

    /// <summary>
    /// Client-supplied idempotency key (also accepted via the Idempotency-Key header).
    /// Used to deduplicate retried submissions so a duplicate credit note is not posted to SAP.
    /// </summary>
    public string? ClientRequestId { get; set; }

    /// <summary>
    /// The reference this system writes into SAP's <c>NumAtCard</c>, derived from
    /// <see cref="ClientRequestId"/> so a retry can find the credit note a lost reply left behind.
    /// </summary>
    /// <remarks>
    /// <see cref="JsonIgnoreAttribute"/>, and that is the guard rather than a convention: a caller
    /// that could name this could name the reference another request derives, and the two would
    /// adopt each other's credit notes. It is set by the service, on the way to SAP, and never bound
    /// from a request body.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SapReference { get; set; }

    /// <summary>
    /// The invoice number the credit was fiscalised under, written into SAP's <c>U_Van_saleorder</c>
    /// on a credit note this system fiscalised before raising it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fiscalisation platform links a receipt it filed to its SAP document by this field, as it does
    /// for a till invoice. Without it, Credit Note Tracking shows such a credit as "Not in SAP yet" even
    /// after its memo has posted. <see cref="SapReference"/> already holds the same value, but in
    /// <c>NumAtCard</c>, which the platform does not search.
    /// </para>
    /// <para>
    /// Server-set and never bound, for the same reason as <see cref="SapReference"/>. Left out of the
    /// SAP payload when null, so a credit note SAP fiscalises after it posts carries nothing here.
    /// </para>
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FiscalReference { get; set; }

    /// <summary>
    /// The SAP posting date (<c>DocDate</c>) of the credit note. Null posts it on the day it is raised.
    /// </summary>
    /// <remarks>
    /// Set for a credit against a van, shop or vending invoice, which is booked on the day that invoice
    /// was — see <see cref="ShopInventory.Common.Sales.CreditMemoPostingDate"/>. Server-set and never
    /// bound: a caller that could name it could back-date a credit into any open period.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateOnly? PostingDate { get; set; }

    [Required(ErrorMessage = "At least one line item is required")]
    [MinLength(1, ErrorMessage = "At least one line item is required")]
    public List<CreateCreditNoteLineRequest> Lines { get; set; } = new();
}

/// <summary>
/// Request to create a credit note line
/// </summary>
public class CreateCreditNoteLineRequest
{
    [Required(ErrorMessage = "Item code is required")]
    public string ItemCode { get; set; } = null!;

    public string? ItemDescription { get; set; }

    [Range(0.0001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    [Range(0, double.MaxValue, ErrorMessage = "Unit price cannot be negative")]
    public decimal UnitPrice { get; set; }

    public decimal DiscountPercent { get; set; }
    public decimal TaxPercent { get; set; }
    public string? WarehouseCode { get; set; }
    public string? ReturnReason { get; set; }
    public string? BatchNumber { get; set; }
    public int? OriginalInvoiceLineId { get; set; }

    /// <summary>
    /// Batch numbers for batch-managed items (required for returns)
    /// </summary>
    public List<CreditNoteBatchRequest>? BatchNumbers { get; set; }

    /// <summary>
    /// Serial numbers for serial-managed items (required for returns). One entry per unit
    /// returned, since SAP counts a serial number as one unit.
    /// </summary>
    public List<CreditNoteSerialRequest>? SerialNumbers { get; set; }
}

/// <summary>
/// Batch number details for credit note line
/// </summary>
public class CreditNoteBatchRequest
{
    public string? BatchNumber { get; set; }
    public decimal Quantity { get; set; }
}

/// <summary>
/// Serial number details for credit note line
/// </summary>
public class CreditNoteSerialRequest
{
    public string? InternalSerialNumber { get; set; }
    public int? SystemSerialNumber { get; set; }
}

/// <summary>
/// Credit note list response
/// </summary>
public class CreditNoteListResponseDto
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public List<CreditNoteDto> CreditNotes { get; set; } = new();
}

#endregion
