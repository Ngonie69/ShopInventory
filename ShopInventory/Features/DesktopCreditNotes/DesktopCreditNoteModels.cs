using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.DesktopCreditNotes;

public sealed record DesktopCreditQuantity(int LineNo, decimal Quantity);
/// <remarks>
/// <c>Note</c> is optional and printed on the fiscal credit after the reason.
///
/// <c>PostToSap</c> is which of the dialog's two actions was taken: <c>true</c> is "Fiscalise and post
/// to SAP", offered once the sale has an invoice, and <c>false</c> is "Fiscalise only". Before the sale
/// posts, "Fiscalise only" still owes SAP the memo, raised once it does; after, it means SAP gets
/// nothing at all — a fiscal correction such as reversing a sale ZIMRA was sent twice.
///
/// <c>SaleInSap</c> is what the form showed when the button was pressed. The two meanings of "Fiscalise
/// only" differ by whether SAP ever hears of the credit, so a form opened before the sale posted is
/// refused rather than taken as the second. Null, from a caller that predates the choice, is not checked.
/// </remarks>
public sealed record CreateDesktopCreditRequest(string RequestKey, string Reason, List<DesktopCreditQuantity> Lines,
    string? Note = null, bool? PostToSap = null, bool? SaleInSap = null);
public sealed record DesktopCreditLine(int LineNo, string Name, decimal Quantity, decimal UnitPrice,
    int TaxId, decimal? TaxPercent, string? TaxCode, string? HsCode);
/// <remarks>
/// <c>ExternalCreditedAmount</c> and <c>ExternalCredits</c> are the credits ZIMRA already holds against the
/// receipt that this dialog did not file. Only REVMax's credit gateway filled them, and it was removed on
/// 2026-12-08; they stay because saved plans and the web app carry them, and the platform's own
/// preflight counts every credit against a receipt it holds.
///
/// <c>OnPlatform</c> is where the original was filed, and so where its credit is filed: the fiscalisation
/// platform when true, REVMax when false. A plan saved before the platform could credit has no such
/// field, reads false, and stays with REVMax, which is retired: such a plan is refused
/// (<see cref="DesktopCreditFiscalRouter"/>).
/// </remarks>
public sealed record DesktopCreditSource(string OriginalFiscalNumber, string Currency, decimal OriginalTotal,
    int DeviceId, int FiscalDayNo, int ReceiptGlobalNo, long? ReceiptId, List<DesktopCreditLine> Lines,
    decimal ExternalCreditedAmount = 0, BuyerApiRequest? Buyer = null, List<string>? ExcludedLines = null,
    List<string>? ExternalCredits = null, bool OnPlatform = false);
public sealed record DesktopCreditPlan(DesktopCreditSource Source, List<DesktopCreditQuantity> Quantities,
    SubmitReceiptApiRequest Receipt, decimal Amount);
/// <summary>A till asking the office for a credit against one of its sales.</summary>
/// <remarks>
/// The same quantities, reason and note a credit takes, and nothing about SAP: a till does not choose
/// how the memo is raised. An approved request is issued as an ordinary credit, and its memo follows
/// the sale into SAP as any other does. <c>RequestKey</c> is a GUID in "N" form, made once per request
/// and sent again unchanged on every retry.
/// </remarks>
public sealed record RequestDesktopCreditRequest(string RequestKey, string Reason, List<DesktopCreditQuantity> Lines,
    string? Note = null);

/// <summary>The office's answer to a till's request. The note is optional to approve and required to decline.</summary>
public sealed record DesktopCreditDecisionRequest(string? Note = null);

/// <summary>One line a credit returns: its receipt line, the receipt's name for it, how many, and their value.</summary>
/// <remarks><c>Amount</c> is tax-inclusive, the receipt's own price times the quantity, rounded to the cent.</remarks>
public sealed record DesktopCreditNoteResultLine(int LineNo, string Name, decimal Quantity, decimal Amount);

/// <remarks>
/// <paramref name="Status"/> is the fiscal half and <paramref name="SapStatus"/> the back-office half,
/// reported separately because the ordinary outcome is that they differ: a credit taken before its
/// sale posts is with ZIMRA at once and owes SAP a document until that evening. One verdict could not
/// say that, and could not tell it from a fiscal filing that failed.
///
/// <paramref name="RequestedByName"/> is set only on a credit a till asked for, and the three decision
/// fields only once the office has approved or declined it. All four are null otherwise.
/// <paramref name="Lines"/> is read from the saved plan; empty when it cannot be.
/// </remarks>
public sealed record DesktopCreditNoteResult(Guid Id, string Number, string Status, decimal Amount,
    string Currency, string Reason, string OriginalFiscalNumber, DateTime CreatedAtUtc,
    string? Message, string? QrCode, string? ReceiptGlobalNo, int? SapDocNum,
    string SapStatus = DesktopCreditSapStatuses.Deferred, string? SapError = null, string? CreditNumber = null,
    string? RequestedByName = null, string? DecidedByName = null, DateTime? DecidedAtUtc = null,
    string? DecisionNote = null, List<DesktopCreditNoteResultLine>? Lines = null);
/// <remarks>
/// <c>SaleInSap</c>: the sale has its own SAP invoice, which decides the action the form offers.
/// <c>RemainingAmount</c>: what ZIMRA will still accept against the receipt — its total, less every credit
/// saved here that was not refused and every credit already filed elsewhere. Never below zero.
/// </remarks>
public sealed record DesktopCreditForm(DesktopCreditSource Source, List<DesktopCreditNoteResult> CreditNotes,
    Dictionary<int, decimal> ReservedQuantities, bool SaleInSap = false, int? SaleSapDocNum = null,
    decimal RemainingAmount = 0);

public interface IDesktopCreditFiscalGateway
{
    Task<DesktopCreditSource> ReadOriginalAsync(DesktopSaleEntity sale, CancellationToken ct);
    Task<FiscalizationResult?> FindAsync(DesktopCreditPlan plan, CancellationToken ct);
    Task<string?> PreflightAsync(DesktopCreditPlan plan, CancellationToken ct);
    Task<FiscalizationResult> SubmitAsync(DesktopCreditPlan plan, CancellationToken ct);
}
