using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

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
    Cancelled = 5,
    OnHold = 6,
    Rejected = 7
}

/// <summary>
/// Indicates where a sales order originated
/// </summary>
public enum SalesOrderSource
{
    Web = 0,
    Mobile = 1,

    /// <summary>
    /// Converted from an order a van sales customer placed themselves in the ordering app.
    /// </summary>
    /// <remarks>
    /// Appended, and the existing values left alone: these are persisted as integers on every sales
    /// order ever written, so renumbering would silently relabel history.
    ///
    /// Distinct from <see cref="Mobile"/>, which means a rep keyed it on a handset. The difference
    /// matters commercially — one is demand the shop expressed unprompted, the other is what a rep
    /// sold them — and it is the only place that distinction is recorded once the order reaches SAP.
    /// </remarks>
    VanSalesCustomer = 2
}

/// <summary>
/// Entity for Sales Orders - pre-invoice orders that can be tracked and converted to invoices
/// </summary>
public class SalesOrderEntity
{
    [Key]
    public int Id { get; set; }

    /// <summary>
    /// SAP Document Entry (if synced)
    /// </summary>
    public int? SAPDocEntry { get; set; }

    /// <summary>
    /// SAP Document Number (if synced)
    /// </summary>
    public int? SAPDocNum { get; set; }

    /// <summary>
    /// Internal order number
    /// </summary>
    [Required]
    [MaxLength(50)]
    public string OrderNumber { get; set; } = null!;

    /// <summary>
    /// Order date
    /// </summary>
    public DateTime OrderDate { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Expected delivery date
    /// </summary>
    public DateTime? DeliveryDate { get; set; }

    /// <summary>
    /// Customer code
    /// </summary>
    [Required]
    [MaxLength(50)]
    public string CardCode { get; set; } = null!;

    /// <summary>
    /// Customer name
    /// </summary>
    [MaxLength(200)]
    public string? CardName { get; set; }

    /// <summary>
    /// Customer reference number
    /// </summary>
    [MaxLength(100)]
    public string? CustomerRefNo { get; set; }

    /// <summary>
    /// The route customer this order was taken from, when a van raised it.
    ///
    /// <see cref="CardCode"/> holds the van's own business partner for these orders — that is the account
    /// SAP bills — so it says which van sold, not who bought. This is the only record of the shop.
    /// Null for every order that did not come from a route-customer van.
    /// </summary>
    public int? RouteCustomerId { get; set; }

    /// <summary>
    /// Code and name as they stood when the order was taken. Snapshots: route customers are hard-deleted,
    /// which nulls the id above, and renaming one must not rewrite the orders it already placed.
    /// </summary>
    [MaxLength(50)]
    public string? RouteCustomerCode { get; set; }

    [MaxLength(200)]
    public string? RouteCustomerName { get; set; }

    /// <summary>
    /// Order status
    /// </summary>
    public SalesOrderStatus Status { get; set; } = SalesOrderStatus.Draft;

    /// <summary>
    /// Comments/Notes
    /// </summary>
    [MaxLength(1000)]
    public string? Comments { get; set; }

    /// <summary>
    /// Salesperson code
    /// </summary>
    public int? SalesPersonCode { get; set; }

    /// <summary>
    /// Salesperson name
    /// </summary>
    [MaxLength(100)]
    public string? SalesPersonName { get; set; }

    /// <summary>
    /// Currency code (e.g., USD, ZIG)
    /// </summary>
    [MaxLength(10)]
    public string? Currency { get; set; } = "USD";

    /// <summary>
    /// Exchange rate at order creation
    /// </summary>
    [Column(TypeName = "decimal(18,6)")]
    public decimal ExchangeRate { get; set; } = 1;

    /// <summary>
    /// Subtotal before tax
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Tax amount
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal TaxAmount { get; set; }

    /// <summary>
    /// Discount percentage
    /// </summary>
    [Column(TypeName = "decimal(5,2)")]
    public decimal DiscountPercent { get; set; }

    /// <summary>
    /// Discount amount
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal DiscountAmount { get; set; }

    /// <summary>
    /// Total order amount
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal DocTotal { get; set; }

    /// <summary>
    /// Shipping address
    /// </summary>
    [MaxLength(500)]
    public string? ShipToAddress { get; set; }

    /// <summary>
    /// Billing address
    /// </summary>
    [MaxLength(500)]
    public string? BillToAddress { get; set; }

    /// <summary>
    /// Warehouse code for default fulfillment
    /// </summary>
    [MaxLength(50)]
    public string? WarehouseCode { get; set; }

    /// <summary>
    /// User who created the order
    /// </summary>
    public Guid? CreatedByUserId { get; set; }

    /// <summary>
    /// User who approved the order
    /// </summary>
    public Guid? ApprovedByUserId { get; set; }

    /// <summary>
    /// Approval date
    /// </summary>
    public DateTime? ApprovedDate { get; set; }

    /// <summary>
    /// Created timestamp
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Last updated timestamp
    /// </summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Invoice ID if order was converted
    /// </summary>
    public int? InvoiceId { get; set; }

    /// <summary>
    /// Whether the order is synced to SAP
    /// </summary>
    public bool IsSynced { get; set; } = false;

    /// <summary>
    /// Last sync error message
    /// </summary>
    [MaxLength(500)]
    public string? SyncError { get; set; }

    /// <summary>
    /// When someone approved the order and it is waiting for the background post to SAP. Null when no
    /// post is owed.
    /// </summary>
    /// <remarks>
    /// The approve call only records this and returns; <c>SalesOrderApprovalPostJob</c> then posts the
    /// order through the same path the approve call used to run in front of the approver, and clears
    /// it under the order's posting lock whether SAP took the order or refused it. On 9 Dec 2026 that
    /// path kept approvers waiting 4 to 22 s, 71% of it SAP adding the order.
    /// <para>
    /// The order keeps its Draft or Pending status until SAP has it, so everything that reads
    /// "Approved" still means "in SAP". The lock-holding edit, status and delete paths refuse an order
    /// while this is set.
    /// </para>
    /// </remarks>
    public DateTime? SapPostRequestedAt { get; set; }

    /// <summary>
    /// Who approved the order that <see cref="SapPostRequestedAt"/> is waiting to post, so the post is
    /// made, and remarked in SAP, in their name, and they hear if SAP refuses it.
    /// </summary>
    public Guid? SapPostRequestedByUserId { get; set; }

    /// <summary>
    /// Where the order originated (Web or Mobile)
    /// </summary>
    public SalesOrderSource Source { get; set; } = SalesOrderSource.Web;

    /// <summary>
    /// Mobile draft request identifier for deduplication
    /// </summary>
    [MaxLength(100)]
    public string? ClientRequestId { get; set; }

    /// <summary>
    /// Notes from the merchandiser (mobile app field notes)
    /// </summary>
    [MaxLength(2000)]
    public string? MerchandiserNotes { get; set; }

    /// <summary>
    /// Mobile device identifier for audit trail
    /// </summary>
    [MaxLength(200)]
    public string? DeviceInfo { get; set; }

    /// <summary>
    /// GPS latitude where the order was created (mobile orders)
    /// </summary>
    [Column(TypeName = "decimal(10,7)")]
    public decimal? Latitude { get; set; }

    /// <summary>
    /// GPS longitude where the order was created (mobile orders)
    /// </summary>
    [Column(TypeName = "decimal(10,7)")]
    public decimal? Longitude { get; set; }

    /// <summary>
    /// Optimistic concurrency token
    /// </summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = null!;

    // Navigation properties
    public virtual ICollection<SalesOrderLineEntity> Lines { get; set; } = new List<SalesOrderLineEntity>();
    public virtual InvoiceEntity? Invoice { get; set; }
    public virtual User? CreatedByUser { get; set; }
    public virtual User? ApprovedByUser { get; set; }
    public virtual RouteCustomerEntity? RouteCustomer { get; set; }
}

/// <summary>
/// Entity for Sales Order Line Items
/// </summary>
public class SalesOrderLineEntity
{
    [Key]
    public int Id { get; set; }

    /// <summary>
    /// Parent Sales Order ID
    /// </summary>
    public int SalesOrderId { get; set; }

    /// <summary>
    /// Line number (0-based)
    /// </summary>
    public int LineNum { get; set; }

    /// <summary>
    /// Item code
    /// </summary>
    [Required]
    [MaxLength(100)]
    public string ItemCode { get; set; } = null!;

    /// <summary>
    /// Item description
    /// </summary>
    [MaxLength(200)]
    public string? ItemDescription { get; set; }

    /// <summary>
    /// Quantity ordered
    /// </summary>
    [Column(TypeName = "decimal(18,4)")]
    public decimal Quantity { get; set; }

    /// <summary>
    /// Quantity fulfilled/delivered
    /// </summary>
    [Column(TypeName = "decimal(18,4)")]
    public decimal QuantityFulfilled { get; set; }

    /// <summary>
    /// Unit price
    /// </summary>
    [Column(TypeName = "decimal(18,4)")]
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// Line discount percentage. Six decimals to match SAP: a special price of 0.66 against a
    /// 0.70 list price is 5.714286%, which decimal(5,2) silently truncated to 5.71.
    /// </summary>
    [Column(TypeName = "decimal(9,6)")]
    public decimal DiscountPercent { get; set; }

    /// <summary>
    /// Tax percentage
    /// </summary>
    [Column(TypeName = "decimal(5,2)")]
    public decimal TaxPercent { get; set; }

    /// <summary>
    /// Line total before tax
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal LineTotal { get; set; }

    /// <summary>
    /// Warehouse code
    /// </summary>
    [MaxLength(50)]
    public string? WarehouseCode { get; set; }

    /// <summary>
    /// Unit of Measure code
    /// </summary>
    [MaxLength(20)]
    public string? UoMCode { get; set; }

    /// <summary>
    /// Batch/Serial number (if applicable)
    /// </summary>
    [MaxLength(100)]
    public string? BatchNumber { get; set; }

    /// <summary>
    /// SAP dimension 1 cost centre code for this line.
    /// </summary>
    [MaxLength(50)]
    public string? CostCentreCode { get; set; }

    /// <summary>
    /// Product ID reference
    /// </summary>
    public int? ProductId { get; set; }

    /// <summary>
    /// SAP object type of the document this line was copied from: 23 for a sales quotation. With
    /// <see cref="BaseEntry"/> and <see cref="BaseLine"/> it is sent on the SAP order line, so SAP
    /// draws the quotation line down and closes the quotation once it is fully ordered. Null on a line
    /// that is not based on a document.
    /// </summary>
    public int? BaseType { get; set; }

    /// <summary>DocEntry of the SAP document this line was copied from.</summary>
    public int? BaseEntry { get; set; }

    /// <summary>LineNum of the line on the SAP document this line was copied from.</summary>
    public int? BaseLine { get; set; }

    // Navigation properties
    public virtual SalesOrderEntity SalesOrder { get; set; } = null!;
    public virtual ProductEntity? Product { get; set; }

    /// <summary>SAP's object type for a sales quotation.</summary>
    public const int SapQuotationObjectType = 23;

    /// <summary>
    /// Copied from a SAP quotation. Its price is the one the customer agreed to, so approval keeps it
    /// rather than re-pricing the line from today's price list.
    /// </summary>
    public bool IsCopiedFromQuotation => BaseType == SapQuotationObjectType && BaseEntry.HasValue;
}
