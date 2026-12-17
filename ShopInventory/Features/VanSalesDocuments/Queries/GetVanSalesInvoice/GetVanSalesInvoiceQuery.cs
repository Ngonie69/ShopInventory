using ErrorOr;
using MediatR;
using ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesInvoices;

namespace ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesInvoice;

/// <summary>One van invoice, by van order: its lines, its receipt, and how far it got.</summary>
public sealed record GetVanSalesInvoiceQuery(string Reference) : IRequest<ErrorOr<VanSalesInvoiceDetail>>;

/// <remarks>
/// <para><c>PostRefusal</c>, <c>FiscaliseRefusal</c>: why the invoice may not be posted to SAP, or fiscalised,
/// on request through <c>POST /api/DesktopIntegration/sales/{reference}/post</c> and <c>.../fiscalise</c>;
/// null where it may. They are the rules the desktop sales console offers its buttons on and those two
/// commands refuse from, so a button this detail warrants is one the command accepts.</para>
/// <para><c>QueueReference</c>, <c>QueueRetryRefusal</c>: the invoice queue entry the sale is posted and signed
/// from, and why it may not be put back in line through <c>POST /api/DesktopIntegration/queue/{reference}/retry</c>
/// — the Exception Center's Retry — or null where it may. A parked entry whose fiscal outcome was unresolved is
/// safe to put back: the posting job asks the device for an existing receipt before it signs.</para>
/// <para><c>CloseRefusal</c>: why the sale may not be closed as not a sale through
/// <c>POST /api/van-sales/invoices/{reference}/close</c>, or null where it may. Only an online sale that never
/// signed, is not in SAP or its queue, and is no longer holding stock while Pending can be closed.</para>
/// <para><c>SignRefusal</c>: why the sale may not be signed and posted from the office through
/// <c>POST /api/van-sales/invoices/{reference}/sign-and-post</c>, or null where it may. The same sales as
/// <c>CloseRefusal</c> qualify, except one with any invoice queue entry (its Retry is the lever) and one whose
/// stock reservation is missing or was cancelled.</para>
/// </remarks>
public sealed record VanSalesInvoiceDetail(
    VanSalesInvoiceRow Invoice,
    string? FiscalQrCode,
    int PostingAttempts,
    string? QueueStatus,
    string? PostRefusal,
    string? FiscaliseRefusal,
    List<VanSalesInvoiceLine> Lines,
    List<VanSalesInvoiceCredit> CreditNotes,
    string? QueueReference = null,
    string? QueueRetryRefusal = null,
    string? CloseRefusal = "Not read.",
    string? SignRefusal = "Not read.");

/// <summary>A credit note against the invoice, as the invoice's drawer states it.</summary>
/// <remarks>
/// <para><c>Key</c>: the same key the credit notes list gives the note, so the page can open it there.</para>
/// <para><c>Origin</c>: <c>SAP</c> for a credit memo, <c>Till</c> for a till credit SAP has not taken yet. One
/// that SAP has taken is listed once, as the memo.</para>
/// <para><c>GivesBack</c>: whether <c>Amount</c> has actually been given back — a memo that was not cancelled,
/// or a till credit the device signed. The rest are still listed, so a refused or pending credit is seen, but
/// they are not taken off the invoice.</para>
/// </remarks>
public sealed record VanSalesInvoiceCredit(
    string Key,
    string Origin,
    string Number,
    DateTime Date,
    decimal Amount,
    string Currency,
    string? Reason,
    bool IsCancelled,
    bool GivesBack);

/// <remarks>
/// <para><c>UnitPrice</c>: As the sale recorded it: net for an online sale, as signed for an offline
/// one.</para>
/// </remarks>
public sealed record VanSalesInvoiceLine(
    int LineNum,
    string ItemCode,
    string? ItemDescription,
    decimal Quantity,
    string? UoMCode,
    decimal UnitPrice,
    decimal DiscountPercent,
    decimal LineTotal,
    string? TaxCode);
