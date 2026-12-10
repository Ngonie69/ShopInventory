using System.Text.Json.Serialization;

namespace ShopInventory.Web.Models;

/// <summary>
/// Sales Order source enum
/// </summary>
public enum SalesOrderSource
{
    Web = 0,
    Mobile = 1
}

/// <summary>
/// Sales Order status enum
/// </summary>
public enum SalesOrderStatus
{
    Draft = 0,
    Pending = 1,
    Approved = 2,
    PartiallyFulfilled = 3,
    Fulfilled = 4,
    Invoiced = Fulfilled,
    Cancelled = 5,
    OnHold = 6,
    Rejected = 7
}

/// <summary>
/// DTO for Sales Order response
/// </summary>
public class SalesOrderDto
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("sapDocEntry")]
    public int? SAPDocEntry { get; set; }

    [JsonPropertyName("sapDocNum")]
    public int? SAPDocNum { get; set; }

    [JsonPropertyName("orderNumber")]
    public string OrderNumber { get; set; } = null!;

    [JsonPropertyName("orderDate")]
    public DateTime OrderDate { get; set; }

    [JsonPropertyName("deliveryDate")]
    public DateTime? DeliveryDate { get; set; }

    [JsonPropertyName("cardCode")]
    public string CardCode { get; set; } = null!;

    [JsonPropertyName("cardName")]
    public string? CardName { get; set; }

    [JsonPropertyName("customerRefNo")]
    public string? CustomerRefNo { get; set; }

    [JsonPropertyName("status")]
    public SalesOrderStatus Status { get; set; }

    public string StatusName => Status.ToString();

    [JsonPropertyName("comments")]
    public string? Comments { get; set; }

    [JsonPropertyName("salesPersonCode")]
    public int? SalesPersonCode { get; set; }

    [JsonPropertyName("salesPersonName")]
    public string? SalesPersonName { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("exchangeRate")]
    public decimal ExchangeRate { get; set; }

    [JsonPropertyName("subTotal")]
    public decimal SubTotal { get; set; }

    [JsonPropertyName("taxAmount")]
    public decimal TaxAmount { get; set; }

    [JsonPropertyName("discountPercent")]
    public decimal DiscountPercent { get; set; }

    [JsonPropertyName("discountAmount")]
    public decimal DiscountAmount { get; set; }

    [JsonPropertyName("docTotal")]
    public decimal DocTotal { get; set; }

    [JsonPropertyName("shipToAddress")]
    public string? ShipToAddress { get; set; }

    [JsonPropertyName("billToAddress")]
    public string? BillToAddress { get; set; }

    [JsonPropertyName("warehouseCode")]
    public string? WarehouseCode { get; set; }

    [JsonPropertyName("createdByUserId")]
    public Guid? CreatedByUserId { get; set; }

    [JsonPropertyName("createdByUserName")]
    public string? CreatedByUserName { get; set; }

    [JsonPropertyName("approvedByUserId")]
    public Guid? ApprovedByUserId { get; set; }

    [JsonPropertyName("approvedByUserName")]
    public string? ApprovedByUserName { get; set; }

    [JsonPropertyName("approvedDate")]
    public DateTime? ApprovedDate { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; }

    [JsonPropertyName("invoiceId")]
    public int? InvoiceId { get; set; }

    [JsonPropertyName("invoiceSapDocNum")]
    public int? InvoiceSapDocNum { get; set; }

    [JsonPropertyName("isSynced")]
    public bool IsSynced { get; set; }

    [JsonPropertyName("syncError")]
    public string? SyncError { get; set; }

    /// <summary>
    /// When the order was approved and queued for its post to SAP; null when no post is waiting.
    /// The API posts it moments after the approve call returns, and the order keeps its status
    /// until SAP has it.
    /// </summary>
    [JsonPropertyName("sapPostRequestedAt")]
    public DateTime? SapPostRequestedAt { get; set; }

    /// <summary>Whether the order is approved and waiting for, or in, its post to SAP.</summary>
    [JsonIgnore]
    public bool IsPostingToSap => SapPostRequestedAt.HasValue;

    [JsonPropertyName("source")]
    public SalesOrderSource Source { get; set; }

    [JsonPropertyName("merchandiserNotes")]
    public string? MerchandiserNotes { get; set; }

    [JsonPropertyName("deviceInfo")]
    public string? DeviceInfo { get; set; }

    [JsonPropertyName("latitude")]
    public decimal? Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public decimal? Longitude { get; set; }

    [JsonPropertyName("rowVersion")]
    public string? RowVersion { get; set; }

    [JsonPropertyName("lines")]
    public List<SalesOrderLineDto> Lines { get; set; } = new();

    public bool IsMobileOrder => Source == SalesOrderSource.Mobile;
}

/// <summary>
/// DTO for Sales Order Line
/// </summary>
public class SalesOrderLineDto
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("lineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("itemCode")]
    public string ItemCode { get; set; } = null!;

    [JsonPropertyName("itemDescription")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("quantityFulfilled")]
    public decimal QuantityFulfilled { get; set; }

    public decimal QuantityRemaining => Quantity - QuantityFulfilled;

    [JsonPropertyName("unitPrice")]
    public decimal UnitPrice { get; set; }

    [JsonPropertyName("discountPercent")]
    public decimal DiscountPercent { get; set; }

    [JsonPropertyName("taxPercent")]
    public decimal TaxPercent { get; set; }

    [JsonPropertyName("lineTotal")]
    public decimal LineTotal { get; set; }

    [JsonPropertyName("warehouseCode")]
    public string? WarehouseCode { get; set; }

    [JsonPropertyName("uoMCode")]
    public string? UoMCode { get; set; }

    [JsonPropertyName("batchNumber")]
    public string? BatchNumber { get; set; }
}

/// <summary>
/// Request to create a sales order
/// </summary>
public class CreateSalesOrderRequest
{
    public DateTime? DeliveryDate { get; set; }
    public string CardCode { get; set; } = null!;
    public string? CardName { get; set; }
    public string? CustomerRefNo { get; set; }
    public string? Comments { get; set; }
    public int? SalesPersonCode { get; set; }
    public string? SalesPersonName { get; set; }
    public string? Currency { get; set; } = "USD";
    public decimal DiscountPercent { get; set; }
    public string? ShipToAddress { get; set; }
    public string? BillToAddress { get; set; }
    public string? WarehouseCode { get; set; }
    public SalesOrderSource Source { get; set; } = SalesOrderSource.Web;
    public string? MerchandiserNotes { get; set; }
    public string? DeviceInfo { get; set; }
    public string? RowVersion { get; set; }
    /// <summary>
    /// Stable client-generated idempotency key. Lets the server deduplicate retried
    /// submissions (lost response, proxy retry, double-click) instead of creating a
    /// second order that auto-posts a duplicate document to SAP.
    /// </summary>
    public string? ClientRequestId { get; set; }
    public List<CreateSalesOrderLineRequest> Lines { get; set; } = new();
}

/// <summary>
/// Request to create a sales order line
/// </summary>
public class CreateSalesOrderLineRequest
{
    public string ItemCode { get; set; } = null!;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal TaxPercent { get; set; }
    public string? WarehouseCode { get; set; }
    public string? UoMCode { get; set; }
    public string? BatchNumber { get; set; }
}

/// <summary>
/// Request to update sales order status
/// </summary>
public class UpdateSalesOrderStatusRequest
{
    public SalesOrderStatus Status { get; set; }
    public string? Comments { get; set; }
}

/// <summary>
/// Sales order list response
/// </summary>
public class SalesOrderListResponse
{
    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("totalPages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("orders")]
    public List<SalesOrderDto> Orders { get; set; } = new();

    /// <summary>All-time counts, present when the request asked for them with includeSummary.</summary>
    [JsonPropertyName("summary")]
    public SalesOrderListSummary? Summary { get; set; }
}

/// <summary>
/// All-time counts for a sales order list's source and view, by the status the list shows. Mirrors the
/// API's SalesOrderListSummaryDto.
/// </summary>
public class SalesOrderListSummary
{
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("draft")]
    public int Draft { get; set; }

    /// <summary>Pending, including approved orders that have not reached SAP.</summary>
    [JsonPropertyName("pending")]
    public int Pending { get; set; }

    /// <summary>Approved and posted to SAP.</summary>
    [JsonPropertyName("approved")]
    public int Approved { get; set; }

    [JsonPropertyName("oldestPendingCreatedAt")]
    public DateTime? OldestPendingCreatedAt { get; set; }

    /// <summary>Every currency the orders use, for the currency filter.</summary>
    [JsonPropertyName("currencies")]
    public List<string> Currencies { get; set; } = [];

    /// <summary>Every status the orders show, for the status tabs.</summary>
    [JsonPropertyName("statuses")]
    public List<SalesOrderStatus> Statuses { get; set; } = [];
}

/// <summary>The columns Mobile Orders sorts by. The names are the API's SalesOrderListSort.</summary>
public enum SalesOrderListSort
{
    Ordered,
    Number,
    Customer,
    Delivery,
    Status,
    Total,
    SapDoc
}

/// <summary>
/// One page of Mobile Orders, filtered and sorted by the API. Text filters match anywhere in the
/// value ignoring case; dates match the calendar day.
/// </summary>
public sealed record SalesOrderPageRequest
{
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 10;
    public SalesOrderSource? Source { get; init; }
    public bool? VanSalesUsersOnly { get; init; }
    public SalesOrderStatus? Status { get; init; }

    /// <summary>Earliest order date. Null for every order ever made.</summary>
    public DateTime? FromDate { get; init; }

    /// <summary>Latest order date, inclusive. Like <see cref="FromDate"/>, the API reads it as a UTC day.</summary>
    public DateTime? ToDate { get; init; }

    /// <summary>With <see cref="FromDate"/>, still return an order waiting on someone that is older.</summary>
    public bool KeepOpenOrders { get; init; }

    /// <summary>Part of the customer code or name.</summary>
    public string? Customer { get; init; }
    public string? OrderNumber { get; init; }
    public DateTime? OrderDate { get; init; }
    public DateTime? DeliveryDate { get; init; }
    public string? Currency { get; init; }
    public string? Total { get; init; }
    public string? SapDocNum { get; init; }
    public SalesOrderListSort SortBy { get; init; } = SalesOrderListSort.Ordered;
    public bool SortDescending { get; init; } = true;
    public bool IncludeSummary { get; init; }
}
