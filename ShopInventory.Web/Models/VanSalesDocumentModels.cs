namespace ShopInventory.Web.Models;

/// <summary>
/// Where a van sales document stands at ZIMRA and in SAP. Mirrors <c>VanSalesDocumentStates</c> on the API,
/// which is the one that decides; these are only the words the page matches on.
/// </summary>
public static class VanSalesDocumentState
{
    public const string Complete = "Complete";
    public const string AwaitingSap = "AwaitingSap";
    public const string NotFiscalised = "NotFiscalised";
    public const string InProgress = "InProgress";
    public const string NeedsAttention = "NeedsAttention";
}

/// <summary>The filters both document lists take.</summary>
public class VanSalesDocumentFilter
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public Guid? RepUserId { get; set; }
    public string? State { get; set; }
    public string? Search { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;

    /// <summary>Invoices only: <c>Online</c> or <c>Offline</c>, or null for both.</summary>
    public string? Channel { get; set; }

    /// <summary>Credit notes only: <c>SAP</c> or <c>Till</c>, or null for both.</summary>
    public string? Origin { get; set; }

    /// <summary>Credit notes only. False leaves cancelled SAP memos out; they are still counted.</summary>
    public bool IncludeCancelled { get; set; } = true;
}

/// <summary>A sum of documents in one currency. Mirrors the API's <c>VanSalesMoneyTotal</c>.</summary>
public class VanSalesMoneyTotalModel
{
    public string Currency { get; set; } = "USD";
    public decimal Amount { get; set; }
    public decimal Vat { get; set; }
    public int Count { get; set; }

    /// <summary>How many of <see cref="Count"/> are in <see cref="Amount"/> without their VAT.</summary>
    public int NetOnlyCount { get; set; }
}

/// <summary>What a period's van invoices add up to, before the state filter.</summary>
public class VanSalesInvoiceSummaryModel
{
    public int Online { get; set; }
    public int Offline { get; set; }
    public List<VanSalesMoneyTotalModel> Totals { get; set; } = [];
    public int NotInSapCount { get; set; }
    public List<VanSalesMoneyTotalModel> NotInSap { get; set; } = [];
    public List<VanSalesVanBacklogModel> NotInSapByVan { get; set; } = [];
}

/// <summary>What one van has sold that SAP has not invoiced yet, in one currency.</summary>
public class VanSalesVanBacklogModel
{
    public string WarehouseCode { get; set; } = string.Empty;
    public string? RepName { get; set; }
    public string Currency { get; set; } = "USD";
    public decimal Amount { get; set; }
    public int Count { get; set; }
}

public class VanSalesStateCounts
{
    public int All { get; set; }
    public int Complete { get; set; }
    public int AwaitingSap { get; set; }
    public int NotFiscalised { get; set; }
    public int InProgress { get; set; }
    public int NeedsAttention { get; set; }
}

public class VanSalesInvoicesResponse
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public VanSalesStateCounts Counts { get; set; } = new();
    public List<VanSalesInvoiceRowModel> Rows { get; set; } = [];
    public List<VanSalesRepOptionModel> Reps { get; set; } = [];
    public VanSalesInvoiceSummaryModel Summary { get; set; } = new();
}

public class VanSalesInvoiceRowModel
{
    public string Reference { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public DateTime TradingDate { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? RepUserId { get; set; }
    public string? RepName { get; set; }
    public string? WarehouseCode { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public string? PaymentMethod { get; set; }
    public decimal Amount { get; set; }
    public decimal? VatAmount { get; set; }
    public bool AmountIncludesVat { get; set; }
    public string Currency { get; set; } = "USD";
    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public string? FiscalReceiptNumber { get; set; }
    public string? FiscalVerificationCode { get; set; }
    public string? FiscalDay { get; set; }
    public string? FiscalDeviceSerial { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Problem { get; set; }

    /// <summary><c>INV10427</c>, as Desktop Sales shows the same sale. Null for an old online sale with no sale row.</summary>
    public string? SaleNumber { get; set; }

    /// <summary>The shop the sale was for, when the van recorded one — whose WhatsApp numbers its invoice goes to.</summary>
    public int? RouteCustomerId { get; set; }

    /// <summary>What the invoice is called on screen: its sale number, or its reference when it has none.</summary>
    public string Number => string.IsNullOrWhiteSpace(SaleNumber) ? Reference : SaleNumber;

    /// <summary>Whether the reference needs showing beside the number, because the number is not the reference.</summary>
    public bool HasSaleNumber => !string.IsNullOrWhiteSpace(SaleNumber);
}

public class VanSalesRepOptionModel
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
}

public class VanSalesInvoiceDetailModel
{
    public VanSalesInvoiceRowModel Invoice { get; set; } = new();
    public string? FiscalQrCode { get; set; }
    public int PostingAttempts { get; set; }
    public string? QueueStatus { get; set; }

    /// <summary>
    /// Why the invoice may not be posted to SAP on request, or null when it may. The API's own rule — the
    /// one Desktop Sales offers its button on — so a button this page shows is one the API accepts.
    /// </summary>
    public string? PostRefusal { get; set; }

    /// <summary>Why the invoice may not be fiscalised again on request, or null when it may.</summary>
    public string? FiscaliseRefusal { get; set; }

    /// <summary>The invoice queue entry the sale is signed and posted from, when it has one.</summary>
    public string? QueueReference { get; set; }

    /// <summary>
    /// Why the queue entry may not be put back in line from the drawer, or null when it may. The rule the
    /// Exception Center's Retry acts on: a failed or parked entry of a sale SAP does not hold yet.
    /// </summary>
    public string? QueueRetryRefusal { get; set; } = "Not read from the API.";

    /// <summary>
    /// Why the sale may not be closed as not a sale, or null when it may: an online sale that never signed,
    /// is not in SAP or its queue, and is no longer holding stock while it waits on the device.
    /// </summary>
    public string? CloseRefusal { get; set; } = "Not read from the API.";

    /// <summary>
    /// Why the sale may not be signed and posted from the office, or null when it may: an online sale the
    /// handset left unsigned, with no queue entry, not in SAP, and no longer holding stock while it waits.
    /// </summary>
    public string? SignRefusal { get; set; } = "Not read from the API.";

    public List<VanSalesInvoiceLineModel> Lines { get; set; } = [];
    public List<VanSalesInvoiceCreditModel> CreditNotes { get; set; } = [];

    /// <summary>
    /// Whether the drawer should offer "Post to SAP". Derived rather than carried, so it cannot contradict
    /// the reason beside it.
    /// </summary>
    public bool CanPostToSap => PostRefusal is null;

    /// <summary>Whether the drawer should offer "Retry fiscalisation".</summary>
    public bool CanRetryFiscalisation => FiscaliseRefusal is null;

    /// <summary>
    /// Whether the drawer should offer "Retry submission" on the invoice's queue entry. The fallback lever:
    /// where the sale can be posted or fiscalised directly, those buttons are the ones offered, so the
    /// operator is not asked to choose between two routes to the same SAP invoice.
    /// </summary>
    public bool CanRetryQueueEntry =>
        QueueRetryRefusal is null
        && !string.IsNullOrWhiteSpace(QueueReference)
        && !CanPostToSap
        && !CanRetryFiscalisation;

    /// <summary>Whether the drawer should offer "Close as not a sale" (to an administrator).</summary>
    public bool CanCloseAsNotSale => CloseRefusal is null;

    /// <summary>Whether the drawer should offer "Sign and post" (to an administrator).</summary>
    public bool CanSignAndPost => SignRefusal is null;
}

/// <summary>What <c>POST api/van-sales/invoices/{reference}/sign-and-post</c> answered.</summary>
/// <param name="Succeeded">Signed: posted to SAP, or handed to the invoice queue to post.</param>
/// <param name="Message">The API's own sentence, for success and refusal alike.</param>
public sealed record VanSalesSignAndPostResult(bool Succeeded, string Message);

/// <summary>A credit note against a van invoice, as the invoice's drawer states it.</summary>
public class VanSalesInvoiceCreditModel
{
    /// <summary>The key the credit notes list gives the same note.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary><c>SAP</c> or <c>Till</c>.</summary>
    public string Origin { get; set; } = string.Empty;

    public string Number { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "USD";
    public string? Reason { get; set; }
    public bool IsCancelled { get; set; }

    /// <summary>Whether the amount has actually been given back, and so comes off the invoice.</summary>
    public bool GivesBack { get; set; }
}

public class VanSalesInvoiceLineModel
{
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public string? UoMCode { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal LineTotal { get; set; }
    public string? TaxCode { get; set; }
}

public class VanSalesCreditNotesResponse
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public bool SapProjectionCurrent { get; set; } = true;
    public VanSalesStateCounts Counts { get; set; } = new();
    public List<VanSalesCreditNoteRowModel> Rows { get; set; } = [];
    public VanSalesCreditNoteSummaryModel Summary { get; set; } = new();
}

/// <summary>What a period's van credit notes add up to.</summary>
public class VanSalesCreditNoteSummaryModel
{
    /// <summary>Before the origin filter.</summary>
    public int Sap { get; set; }

    /// <summary>Before the origin filter.</summary>
    public int Till { get; set; }

    /// <summary>Before cancelled notes are left out.</summary>
    public int Cancelled { get; set; }

    public int InvoicesReversed { get; set; }
    public List<VanSalesMoneyTotalModel> Credited { get; set; } = [];
    public List<VanSalesCustomerCreditModel> TopCustomers { get; set; } = [];
}

public class VanSalesCustomerCreditModel
{
    public string? CustomerCode { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string Currency { get; set; } = "USD";
    public decimal Amount { get; set; }
    public int Count { get; set; }
}

public class VanSalesCreditNoteRowModel
{
    public string Key { get; set; } = string.Empty;
    public string Origin { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public string Number { get; set; } = string.Empty;
    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public decimal Amount { get; set; }
    public decimal? VatAmount { get; set; }
    public string Currency { get; set; } = "USD";
    public string? Reason { get; set; }
    public bool IsCancelled { get; set; }
    public List<VanSalesCreditedInvoiceModel> CreditedInvoices { get; set; } = [];
    public string? FiscalReceiptNumber { get; set; }
    public string? FiscalVerificationCode { get; set; }
    public string? FiscalQrCode { get; set; }
    public string? FiscalDay { get; set; }
    public string? FiscalDeviceSerial { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Problem { get; set; }

    /// <summary>
    /// On a credit raised at the till: its own id, which a refused SAP memo is sent again by. Null on a
    /// memo read from SAP.
    /// </summary>
    public Guid? CreditId { get; set; }

    /// <summary>
    /// Where that credit's SAP memo stands (<c>DesktopCreditSapStatuses</c>), once ZIMRA has accepted it.
    /// </summary>
    public string? CreditSapStatus { get; set; }
}

public class VanSalesCreditedInvoiceModel
{
    public string Reference { get; set; } = string.Empty;
    public int? SapDocNum { get; set; }
    public string? CustomerName { get; set; }
    public string? RepName { get; set; }

    /// <summary>The invoice total, when known. See <see cref="AmountIncludesVat"/> before setting it against a credit.</summary>
    public decimal? Amount { get; set; }
    public bool AmountIncludesVat { get; set; }
    public string? Currency { get; set; }
    public DateTime? SoldOn { get; set; }

    /// <summary><c>Online</c> or <c>Offline</c>.</summary>
    public string? Channel { get; set; }
    public string? WarehouseCode { get; set; }
}
