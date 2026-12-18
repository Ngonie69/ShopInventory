using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ShopInventory.Models;

public class Invoice : ISapDocumentAmounts
{
    [JsonPropertyName("DocEntry")]
    public int DocEntry { get; set; }

    [JsonPropertyName("DocNum")]
    public int DocNum { get; set; }

    [JsonPropertyName("DocDate")]
    public string? DocDate { get; set; }

    [JsonPropertyName("DocDueDate")]
    public string? DocDueDate { get; set; }

    [JsonPropertyName("CardCode")]
    [Required(ErrorMessage = "Customer code is required")]
    public string? CardCode { get; set; }

    [JsonPropertyName("CardName")]
    public string? CardName { get; set; }

    [JsonPropertyName("NumAtCard")]
    public string? NumAtCard { get; set; } // Customer reference number

    [JsonPropertyName("Comments")]
    public string? Comments { get; set; }

    [JsonPropertyName("DocTotal")]
    public decimal DocTotal { get; set; }

    [JsonPropertyName("DocTotalFc")]
    public decimal DocTotalFc { get; set; }

    [JsonPropertyName("VatSum")]
    public decimal VatSum { get; set; }

    /// <summary>
    /// The tax in the document's own currency. <see cref="VatSum"/> is in local currency (USD). Filled only
    /// by a read of the whole invoice; no <c>$select</c> names it.
    /// </summary>
    [JsonPropertyName("VatSumFc")]
    public decimal? VatSumFc { get; set; }

    [JsonPropertyName("DocCurrency")]
    public string? DocCurrency { get; set; }

    [JsonPropertyName("UserSign")]
    public int? UserSign { get; set; }

    [JsonPropertyName("DocumentStatus")]
    public string? DocumentStatus { get; set; }

    [JsonPropertyName("DocStatus")]
    public string? DocStatus { get; set; }

    [JsonPropertyName("Cancelled")]
    public string? Cancelled { get; set; }

    /// <summary>
    /// <c>csNo</c>, or <c>csYes</c> on an invoice that has been cancelled, or <c>csCancellation</c> on
    /// the document that cancels one. Only read where it is selected; null everywhere else.
    /// </summary>
    [JsonPropertyName("CancelStatus")]
    public string? CancelStatus { get; set; }

    [JsonPropertyName("PaidToDate")]
    public decimal PaidToDate { get; set; }

    /// <summary>
    /// What has been paid, in the document's own currency. <see cref="PaidToDate"/> is in local
    /// currency (USD). Filled only by a read of the whole invoice; no <c>$select</c> names it.
    /// </summary>
    [JsonPropertyName("PaidToDateFC")]
    public decimal? PaidToDateFC { get; set; }

    [JsonPropertyName("SalesPersonCode")]
    public int? SalesPersonCode { get; set; }

    [JsonPropertyName("Address")]
    public string? Address { get; set; }

    [JsonPropertyName("Address2")]
    public string? Address2 { get; set; }

    [JsonPropertyName("ContactPersonCode")]
    public int? ContactPersonCode { get; set; }

    [JsonPropertyName("AttachmentEntry")]
    public int? AttachmentEntry { get; set; }

    [JsonPropertyName("U_Van_saleorder")]
    public string? U_Van_saleorder { get; set; }

    [JsonPropertyName("DocumentLines")]
    [Required(ErrorMessage = "At least one document line is required")]
    [MinLength(1, ErrorMessage = "At least one document line is required")]
    public List<InvoiceLine>? DocumentLines { get; set; }

    // Read through Common.Sales.SapDocumentAmounts. Nothing reads an invoice's header discount or rate.
    decimal? ISapDocumentAmounts.DocTotal => DocTotal;
    decimal? ISapDocumentAmounts.DocTotalFc => DocTotalFc;
    decimal? ISapDocumentAmounts.VatSum => VatSum;
    decimal? ISapDocumentAmounts.TotalDiscount => null;
    decimal? ISapDocumentAmounts.TotalDiscountFC => null;
    decimal? ISapDocumentAmounts.DocRate => null;
}

public class InvoiceLine : ISapDocumentLineAmounts
{
    [JsonPropertyName("LineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("ItemCode")]
    [Required(ErrorMessage = "Item code is required")]
    public string? ItemCode { get; set; }

    [JsonPropertyName("ItemDescription")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("Quantity")]
    [Range(0.00001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("UnitPrice")]
    [Range(0, double.MaxValue, ErrorMessage = "Unit price cannot be negative")]
    public decimal UnitPrice { get; set; }

    [JsonPropertyName("Price")]
    public decimal Price { get; set; }

    /// <summary>
    /// The gross unit price BEFORE any line discount. Rarely what you want.
    /// </summary>
    /// <remarks>
    /// SAP fills this from the price list, so on a discounted line it is not what the customer paid:
    /// on invoice 769617 it is 2.76 against a <see cref="PriceAfterVAT"/> of 1.38. Anything declaring
    /// money — a fiscal receipt above all — wants <see cref="PriceAfterVAT"/> and
    /// <see cref="GrossTotal"/>.
    /// </remarks>
    [JsonPropertyName("GrossPrice")]
    public decimal GrossPrice { get; set; }

    /// <summary>The gross unit price after the line discount — what the customer actually paid.</summary>
    [JsonPropertyName("PriceAfterVAT")]
    public decimal PriceAfterVAT { get; set; }

    /// <summary>The gross line total after the line discount, i.e. <see cref="LineTotal"/> plus its VAT.</summary>
    [JsonPropertyName("GrossTotal")]
    public decimal GrossTotal { get; set; }

    /// <summary>
    /// The SAP VAT group code (OVTG.Code) — <c>O01</c>, <c>O8</c>, <c>O0</c>.
    /// </summary>
    /// <remarks>
    /// This, not <see cref="TaxCode"/>, is where the code lives on a marketing document line: SAP
    /// returns TaxCode null and puts the code here. A tax mapping keyed on TaxCode therefore matches
    /// nothing and every line silently falls to the standard-rated default, which charges a zero-rated
    /// line VAT it does not owe and declares it that way to ZIMRA.
    /// </remarks>
    [JsonPropertyName("VatGroup")]
    public string? VatGroup { get; set; }

    [JsonPropertyName("LineTotal")]
    public decimal LineTotal { get; set; }

    /// <summary>
    /// <see cref="LineTotal"/> in the document's own currency; zero or absent on a USD invoice. Lines come
    /// back whole whatever the header <c>$select</c> names, so this needs no select of its own.
    /// </summary>
    [JsonPropertyName("RowTotalFC")]
    public decimal? RowTotalFC { get; set; }

    /// <summary><see cref="GrossTotal"/> in the document's own currency; zero or absent on a USD invoice.</summary>
    [JsonPropertyName("GrossTotalFC")]
    public decimal? GrossTotalFC { get; set; }

    decimal? ISapDocumentLineAmounts.LineTotal => LineTotal;

    [JsonPropertyName("WarehouseCode")]
    public string? WarehouseCode { get; set; }

    [JsonPropertyName("TaxCode")]
    public string? TaxCode { get; set; }

    [JsonPropertyName("DiscountPercent")]
    [Range(0, 100, ErrorMessage = "Discount percent must be between 0 and 100")]
    public decimal DiscountPercent { get; set; }

    [JsonPropertyName("UoMCode")]
    public string? UoMCode { get; set; }

    [JsonPropertyName("UoMEntry")]
    public int? UoMEntry { get; set; }

    /// <summary>
    /// How much of this line SAP still lets a target document be based on — for an A/R invoice, how
    /// much of it is still creditable.
    /// </summary>
    /// <remarks>
    /// SAP lowers it as credit memos are based on the line and closes the line at zero, whether the
    /// credit memo came from this app or was keyed in SAP. Paying the invoice does not touch it:
    /// invoice 772109 read <c>bost_Close</c> as a document with every line still fully open, until
    /// credit memo 55294 was based on it and took every line to zero. <c>OpenAmount</c> beside it did
    /// not move, so it is no measure of what has been credited.
    ///
    /// <para>Nullable on purpose. A read that did not carry the field is not a line with nothing
    /// open, and the over-credit guard refuses rather than guess.</para>
    /// </remarks>
    [JsonPropertyName("RemainingOpenQuantity")]
    public decimal? RemainingOpenQuantity { get; set; }

    /// <summary><c>bost_Open</c> or <c>bost_Close</c>; closed once nothing is left to credit.</summary>
    [JsonPropertyName("LineStatus")]
    public string? LineStatus { get; set; }

    /// <summary>
    /// Batch numbers used in this invoice line (returned by SAP)
    /// </summary>
    [JsonPropertyName("BatchNumbers")]
    public List<InvoiceLineBatch>? BatchNumbers { get; set; }


    /// <summary>
    /// SAP's gross profit on the line, in the company's local currency (USD): the line total less the
    /// stock cost SAP relieved when the goods left. Null when SAP did not send it.
    /// </summary>
    [JsonPropertyName("GrossProfit")]
    public decimal? GrossProfit { get; set; }
}

/// <summary>
/// Batch number information from SAP invoice line
/// </summary>
public class InvoiceLineBatch
{
    [JsonPropertyName("BatchNumber")]
    public string? BatchNumber { get; set; }

    [JsonPropertyName("Quantity")]
    public decimal Quantity { get; set; }
}

public class CreateInvoiceRequest
{
    [Required(ErrorMessage = "Customer code is required")]
    public string? CardCode { get; set; }

    public string? DocDate { get; set; }

    public string? DocDueDate { get; set; }

    /// <summary>
    /// Optional SAP B1 A/R Invoice numbering series. If omitted, the API uses SAP:InvoiceSeries when configured.
    /// </summary>
    public int? Series { get; set; }

    /// <summary>
    /// Customer reference number (required)
    /// </summary>
    [Required(ErrorMessage = "NumAtCard (customer reference) is required")]
    public string? NumAtCard { get; set; }

    public string? Comments { get; set; }

    [Required(ErrorMessage = "Currency is required")]
    public string? DocCurrency { get; set; }

    public int? SalesPersonCode { get; set; }

    /// <summary>
    /// Van sale order reference (UDF). Used as unique identifier to prevent duplicate invoices in SAP.
    /// </summary>
    public string? U_Van_saleorder { get; set; }

    /// <summary>
    /// The invoice number the mobile device generated for this sale.
    /// </summary>
    /// <remarks>
    /// Written to whichever UDF <c>Fiscalisation:Udf:InvoiceNumberField</c> names — <c>U_Comex</c> in
    /// production — rather than to a fixed property, because the field does not exist in every company
    /// and posting an undefined UDF makes the Service Layer refuse the whole document. Ignored entirely
    /// while that setting is blank.
    ///
    /// It is also the receipt number sent to the fiscalisation platform, which is the point of carrying
    /// it: the platform keys idempotency on (taxpayer, receipt type, invoice number), and until both
    /// sides use one string a sale fiscalised from the handset and the same sale fiscalised from its SAP
    /// invoice are two unrelated receipts to ZIMRA.
    /// </remarks>
    public string? MobileInvoiceNumber { get; set; }

    /// <summary>
    /// The verification code of the receipt this sale was fiscalised under before the invoice existed.
    /// </summary>
    /// <remarks>
    /// Written to <c>Fiscalisation:Udf:FiscalCodeField</c> (<c>U_Fiscal_Code</c>) so SAP layouts can
    /// print it. Set internally from the sale's own receipt, never from a request body: a code that does
    /// not match the receipt would be printed on the customer's invoice.
    /// </remarks>
    [JsonIgnore]
    public string? FiscalVerificationCode { get; set; }

    /// <summary>The receipt's ZIMRA QR URL, written to <c>Fiscalisation:Udf:FiscalUrlField</c> (<c>U_Fiscal_Url</c>).</summary>
    [JsonIgnore]
    public string? FiscalQrUrl { get; set; }

    /// <summary>
    /// Expected number of crates attached to this invoice for crate reconciliation.
    /// When zero or omitted, no crate transaction is registered.
    /// </summary>
    [Range(0, double.MaxValue, ErrorMessage = "Crate quantity cannot be negative")]
    public decimal? CrateQuantity { get; set; }

    /// <summary>
    /// Client-supplied idempotency key (also accepted via the Idempotency-Key header).
    /// Deduplicates retried web invoice submissions that have no U_Van_saleorder business key,
    /// so a duplicate invoice is not posted to SAP.
    /// </summary>
    public string? ClientRequestId { get; set; }

    [Required(ErrorMessage = "At least one line item is required")]
    [MinLength(1, ErrorMessage = "At least one line item is required")]
    public List<CreateInvoiceLineRequest>? Lines { get; set; }
}

public class CreateInvoiceLineRequest
{
    [Required(ErrorMessage = "Item code is required")]
    public string? ItemCode { get; set; }

    [Required(ErrorMessage = "Quantity is required")]
    [Range(0.00001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    [Required(ErrorMessage = "Unit price is required")]
    [Range(0.00001, double.MaxValue, ErrorMessage = "Unit price must be greater than zero")]
    public decimal? UnitPrice { get; set; }

    /// <summary>
    /// Warehouse code (REQUIRED for batch validation - prevents negative quantities)
    /// </summary>
    [Required(ErrorMessage = "Warehouse code is required for each line")]
    public string? WarehouseCode { get; set; }

    public string? TaxCode { get; set; }

    [Range(0, 100, ErrorMessage = "Discount percent must be between 0 and 100")]
    public decimal? DiscountPercent { get; set; }

    /// <summary>
    /// Unit of Measure code (e.g., "KG", "PC", "BOX")
    /// Used for quantity conversion to inventory UoM
    /// </summary>
    public string? UoMCode { get; set; }

    /// <summary>
    /// SAP UoM Entry identifier (alternative to UoMCode)
    /// </summary>
    public int? UoMEntry { get; set; }

    /// <summary>
    /// G/L Account code for the line
    /// </summary>
    public string? AccountCode { get; set; }

    /// <summary>
    /// SAP dimension 1 cost centre code for the line.
    /// Mapped to the document line CostingCode field in SAP Service Layer.
    /// </summary>
    public string? CostCentreCode { get; set; }

    /// <summary>
    /// Batch numbers for batch-managed items.
    /// REQUIRED for batch-managed items unless auto-allocation is enabled.
    /// Sum of batch quantities must equal line quantity (in inventory UoM).
    /// </summary>
    public List<BatchNumberRequest>? BatchNumbers { get; set; }

    /// <summary>
    /// Serial numbers for serial-managed items.
    /// REQUIRED for serial-managed items: SAP counts one unit per serial number, so exactly one
    /// entry per unit of the line quantity must be supplied.
    /// </summary>
    public List<SerialNumberRequest>? SerialNumbers { get; set; }

    /// <summary>
    /// Whether to auto-allocate batches using FIFO/FEFO if BatchNumbers is not specified.
    /// Defaults to true. Set to false to require explicit batch allocation.
    /// </summary>
    public bool AutoAllocateBatches { get; set; } = true;

    /// <summary>
    /// The SAP document this line is based on: 17 for a sales order. Set with <see cref="BaseEntry"/>
    /// and <see cref="BaseLine"/>, SAP records the order line as invoiced and closes it once nothing is
    /// left open.
    /// </summary>
    /// <remarks>
    /// <c>[JsonIgnore]</c>, as are the other two: set in-process by consolidation from an order it has
    /// read back from SAP, not accepted from a request body.
    /// </remarks>
    [JsonIgnore]
    public int? BaseType { get; set; }

    /// <summary>The base document's DocEntry.</summary>
    [JsonIgnore]
    public int? BaseEntry { get; set; }

    /// <summary>The base document's LineNum.</summary>
    [JsonIgnore]
    public int? BaseLine { get; set; }
}

/// <summary>
/// Batch number details for invoice line
/// </summary>
public class BatchNumberRequest
{
    /// <summary>
    /// The batch number (must exist in the specified warehouse)
    /// </summary>
    [Required(ErrorMessage = "Batch number is required")]
    public string? BatchNumber { get; set; }

    /// <summary>
    /// Quantity from this batch (in inventory UoM, must be positive)
    /// </summary>
    [Required(ErrorMessage = "Quantity is required")]
    [Range(0.00001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    /// <summary>
    /// Expiry date of the batch (for information/validation)
    /// </summary>
    public DateTime? ExpiryDate { get; set; }
}

/// <summary>
/// Serial number details for a document line. One entry stands for one unit.
/// </summary>
public class SerialNumberRequest
{
    /// <summary>
    /// The serial number as SAP knows it (IntrSerial), which must exist in the line's warehouse.
    /// </summary>
    [Required(ErrorMessage = "Serial number is required")]
    public string? InternalSerialNumber { get; set; }

    /// <summary>
    /// SAP system serial number (OSRN.AbsEntry). Optional — SAP resolves the serial without it.
    /// </summary>
    public int? SystemSerialNumber { get; set; }
}
