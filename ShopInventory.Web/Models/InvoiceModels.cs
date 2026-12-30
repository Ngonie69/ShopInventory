namespace ShopInventory.Web.Models;

public class InvoiceDto
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string? DocDate { get; set; }
    public string? DocDueDate { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
    public string? NumAtCard { get; set; }
    public string? Comments { get; set; }
    public string? DocStatus { get; set; }
    public string? Remarks { get; set; }
    public string? VanSaleOrderNumber { get; set; }
    public bool IsVanSalesInvoice { get; set; }
    public decimal DocTotal { get; set; }
    public decimal VatSum { get; set; }
    public decimal PaidToDate { get; set; }
    public string? DocCurrency { get; set; }

    /// <summary>
    /// The currency every amount here is in, when the read was asked for the invoice's own: "ZiG". Null means
    /// US dollars, whatever <see cref="DocCurrency"/> says.
    /// </summary>
    public string? AmountsCurrency { get; set; }
    public bool? IsFiscalized { get; set; }
    public string FiscalizationStatus { get; set; } = "Unknown";

    /// <summary>
    /// Reposted after the SAP update and already fiscalised under its old number; the API refuses to
    /// fiscalise it again.
    /// </summary>
    public bool IsRepostedAfterSapUpdate { get; set; }

    /// <summary>
    /// The sale this invoice records when it was posted before its fiscal receipt; the receipt is the
    /// sale's to sign, and the API refuses to fiscalise the invoice.
    /// </summary>
    public string? ReceiptPendingOnSale { get; set; }
    public string? FiscalQrCode { get; set; }
    public int? FiscalReceiptGlobalNo { get; set; }
    public DateTime? FiscalizedAtUtc { get; set; }
    public List<InvoiceLineDto>? Lines { get; set; }
}

public class InvoiceLineDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal GrossPrice { get; set; }
    public decimal LineTotal { get; set; }
    public string? WarehouseCode { get; set; }
    public decimal DiscountPercent { get; set; }
    public string? UoMCode { get; set; }
}

public class InvoiceListResponse
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public bool HasMore { get; set; }
    public List<InvoiceDto>? Invoices { get; set; }

    /// <summary>Totals over every matching invoice, when asked for. Mirrors InvoiceListSummaryDto.</summary>
    public InvoiceListSummary? Summary { get; set; }

    /// <summary>A fiscal filter's scan stopped at its limit; invoices past it were not considered.</summary>
    public bool ScanLimitReached { get; set; }
}

/// <summary>The Invoices tiles, over every invoice the filters match.</summary>
public class InvoiceListSummary
{
    public int Count { get; set; }
    public decimal Total { get; set; }
    public decimal Vat { get; set; }
    public int Customers { get; set; }

    /// <summary>How many could be fiscalised; known only when the fiscal state was looked up for every match.</summary>
    public int? FiscalisableCount { get; set; }
}

/// <summary>
/// The Invoices page's own options on top of the list's filters: the quick search, the fiscal filter, the
/// tiles, a fresh scan, and "every invoice still to fiscalise".
/// </summary>
public sealed record InvoicePageOptions(
    string? Search = null,
    string? FiscalStatus = null,
    bool IncludeSummary = false,
    bool Refresh = false,
    bool FiscalisableOnly = false);

public class InvoiceDateResponse
{
    public string? Date { get; set; }
    public string? FromDate { get; set; }
    public string? ToDate { get; set; }
    public string? Customer { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public bool HasMore { get; set; }
    public List<InvoiceDto>? Invoices { get; set; }
}

public class CreateInvoiceRequest
{
    public string CardCode { get; set; } = string.Empty;
    public string? NumAtCard { get; set; }
    public string? Comments { get; set; }
    public string? DocCurrency { get; set; }
    public decimal? CrateQuantity { get; set; }
    public string? ClientRequestId { get; set; }
    public List<CreateInvoiceLineRequest> Lines { get; set; } = new();
}

public class CreateInvoiceLineRequest
{
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal? UnitPrice { get; set; }

    /// <summary>
    /// Warehouse code (REQUIRED for batch validation - prevents negative quantities)
    /// </summary>
    public string WarehouseCode { get; set; } = string.Empty;

    public decimal? DiscountPercent { get; set; }

    /// <summary>
    /// Unit of Measure code (e.g., "KG", "PC", "BOX")
    /// </summary>
    public string? UoMCode { get; set; }

    /// <summary>
    /// SAP UoM Entry identifier
    /// </summary>
    public int? UoMEntry { get; set; }

    /// <summary>
    /// Single batch number (for simple allocation) - REQUIRED for batch-managed items
    /// </summary>
    public string? BatchNumber { get; set; }

    /// <summary>
    /// Multiple batch allocations for batch-managed items.
    /// Sum of batch quantities must equal line quantity (in inventory UoM).
    /// </summary>
    public List<BatchNumberRequest>? BatchNumbers { get; set; }

    /// <summary>
    /// Whether to auto-allocate batches using FIFO/FEFO if BatchNumbers is not specified.
    /// </summary>
    public bool AutoAllocateBatches { get; set; } = true;

    /// <summary>
    /// G/L Account code for revenue posting (optional)
    /// </summary>
    public string? AccountCode { get; set; }

    /// <summary>
    /// Cost Centre code for cost allocation
    /// </summary>
    public string? CostCentreCode { get; set; }
}

/// <summary>
/// Batch number details for invoice line
/// </summary>
public class BatchNumberRequest
{
    /// <summary>
    /// The batch number
    /// </summary>
    public string BatchNumber { get; set; } = string.Empty;

    /// <summary>
    /// Quantity from this batch (in inventory UoM)
    /// </summary>
    public decimal Quantity { get; set; }

    /// <summary>
    /// Expiry date of the batch
    /// </summary>
    public DateTime? ExpiryDate { get; set; }
}

public class InvoiceCreatedResponse
{
    public string Message { get; set; } = string.Empty;
    public InvoiceDto? Invoice { get; set; }
    public FiscalizationResult? Fiscalization { get; set; }
}

public class FiscalizationResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? QRCode { get; set; }
    public string? FiscalDayNo { get; set; }
    public string? ReceiptGlobalNo { get; set; }
    public string? ReceiptCounter { get; set; }
    public string? DeviceSerial { get; set; }
    public string? VerificationCode { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorDetails { get; set; }
    public string? InvoiceNumber { get; set; }
    public bool Skipped { get; set; }
    public bool Queued { get; set; }

    /// <summary>
    /// The document was already fiscalised, so this attempt filed nothing: either we knew before
    /// asking, or the fiscalisation platform refused it as already fiscalised and the receipt it
    /// already holds was adopted.
    /// </summary>
    /// <remarks>
    /// Not the same as <see cref="Skipped"/>, which is also true when fiscalisation is switched off.
    /// This one is the good outcome — ZIMRA has a receipt — and never a reason to offer a retry.
    /// </remarks>
    public bool AlreadyFiscalised { get; set; }

    /// <summary>
    /// The document's fiscal state is unknown and must be resolved by looking it up, not by sending it
    /// again.
    /// </summary>
    /// <remarks>
    /// The API has always sent this; nothing here read it, so every caller that offered a retry offered
    /// it on exactly the failure that must not be retried. A receipt may already exist at FDMS, and a
    /// duplicate fiscal receipt cannot be withdrawn.
    /// </remarks>
    public bool RequiresReconciliation { get; set; }

    public string? RawRequestJson { get; set; }
    public string? RawResponseJson { get; set; }
}
