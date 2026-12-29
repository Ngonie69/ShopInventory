using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.CreditNoteApprovals;

/// <summary>
/// What the fiscal platform holds against an invoice's receipt: the figure its credit-note preflight checks
/// RCPT035 against, which a credit memo has to fit inside to be fiscalised at all.
/// </summary>
/// <remarks>
/// SAP's credit memos are not the whole count. For an invoice REVMax filed before the platform, ZIMRA also holds
/// the credits REVMax filed itself, some of which no SAP credit memo shows; the console's Legacy originals page
/// lists them. Only the platform knows those, so it is asked. It reads the total ZIMRA's own page shows credited
/// too, so a credit nobody holds a document for still counts (<see cref="PlatformCreditStanding.UnlistedCredit"/>).
/// </remarks>
public interface IPlatformCreditStanding
{
    /// <summary>
    /// The standing of the receipt a credit memo against this SAP invoice is filed against, or null when this
    /// app does not fiscalise through the platform, so there is nothing to ask. Throws when the platform cannot
    /// be asked.
    /// </summary>
    /// <param name="invoiceNo">The invoice's SAP DocNum.</param>
    /// <param name="sapInvoice">
    /// The invoice's currency and total in SAP, or null when SAP gives none. The platform reads a REVMax invoice
    /// nobody registered from ZIMRA only when the receipt there agrees with them.
    /// </param>
    /// <param name="saleReference">
    /// The invoice's own <c>U_Van_saleorder</c>. A till, van or vending sale is fiscalised under it before SAP
    /// has the invoice, so the platform holds nothing under the DocNum.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<PlatformCreditStanding?> ReadAsync(
        string invoiceNo,
        CreditStandingInvoiceTotal? sapInvoice,
        string? saleReference,
        CancellationToken cancellationToken);
}

/// <param name="Origin">Console (the platform filed it), Legacy (an invoice REVMax filed), NotFound, or Ambiguous.</param>
/// <param name="Currency">The receipt's currency, which every amount here is in.</param>
/// <param name="TotalCredited">What the preflight counts as already credited against the receipt.</param>
/// <param name="Credits">
/// The credits the platform has a document for, one by one, to tell which SAP credit memos they already include.
/// They come to <paramref name="TotalCredited"/> less <paramref name="UnlistedCredit"/>.
/// </param>
/// <param name="Detail">Why nothing was found, for NotFound and Ambiguous; for Legacy, what the figure may be missing.</param>
/// <param name="UnlistedCredit">
/// The part of <paramref name="TotalCredited"/> ZIMRA shows and the platform has no document for. It may be the very
/// SAP credit memos that are not among <paramref name="Credits"/>, so it is weighed against them, never added to
/// them. Zero from a platform that does not read ZIMRA's total.
/// </param>
public sealed record PlatformCreditStanding(
    string Origin,
    string? Currency,
    decimal OriginalTotal,
    decimal TotalCredited,
    IReadOnlyList<PlatformCredit> Credits,
    string? Detail,
    decimal UnlistedCredit = 0m)
{
    public const string ConsoleOrigin = "Console";
    public const string LegacyOrigin = "Legacy";

    /// <summary>Whether the platform holds the original, so its figure is the one ZIMRA will be asked about.</summary>
    public bool Found => Origin is ConsoleOrigin or LegacyOrigin;

    /// <summary>Whether the platform filed the original itself.</summary>
    public bool IsConsole => Origin == ConsoleOrigin;

    public bool IsLegacy => Origin == LegacyOrigin;
}

/// <param name="DocumentNo">The credit's number as filed with ZIMRA: a SAP DocNum, <c>3180-62075</c> from REVMax, <c>CN-797356</c>.</param>
/// <param name="SapDocNum">The SAP credit memo it was filed for, when its number is one.</param>
public sealed record PlatformCredit(string DocumentNo, int? SapDocNum, decimal Amount, bool FiledByRevMax);

/// <summary>Asks the platform's <c>GET /api/receipts/credit-standing</c>.</summary>
/// <remarks>
/// The endpoint finds a receipt by the number it was filed under and never reads SAP, so the sale reference is
/// this side's to send. The order is the one the platform picks a SAP credit memo's original in
/// (<c>SapCreditNoteLinkResolver</c>, Fiscalisation #506): a receipt it filed under the DocNum, else one it filed
/// under the sale's reference, else the invoice REVMax filed under the DocNum. A sale both of them filed is
/// therefore weighed against the platform's receipt, the one the memo will be filed against.
/// <para>
/// The invoice's currency and total go with the DocNum only. They have the platform look for a receipt REVMax filed,
/// and REVMax filed SAP invoices under their DocNum, never under a sale's reference.
/// </para>
/// </remarks>
internal sealed class PlatformCreditStandingReader(
    IFiscalisationApiClient client,
    IOptions<FiscalisationSettings> settings) : IPlatformCreditStanding
{
    public async Task<PlatformCreditStanding?> ReadAsync(
        string invoiceNo,
        CreditStandingInvoiceTotal? sapInvoice,
        string? saleReference,
        CancellationToken cancellationToken)
    {
        var current = settings.Value;
        if (!current.Enabled || string.IsNullOrWhiteSpace(invoiceNo))
        {
            return null;
        }

        var underDocNum = await AskAsync(invoiceNo, sapInvoice, cancellationToken);
        if (underDocNum.IsConsole || string.IsNullOrWhiteSpace(saleReference))
        {
            return underDocNum;
        }

        var underReference = await AskAsync(current.BuildPreSapInvoiceNo(saleReference), sapInvoice: null, cancellationToken);
        return underReference.IsConsole ? underReference : underDocNum;
    }

    private async Task<PlatformCreditStanding> AskAsync(
        string invoiceNo,
        CreditStandingInvoiceTotal? sapInvoice,
        CancellationToken cancellationToken)
    {
        var response = await client.GetCreditStandingAsync(invoiceNo, sapInvoice, cancellationToken);

        return new PlatformCreditStanding(
            response.Origin,
            string.IsNullOrWhiteSpace(response.Currency) ? null : response.Currency.Trim(),
            Math.Abs(response.OriginalTotal),
            Math.Abs(response.TotalCredited),
            // The unlisted entry is an amount and no document; it is carried as UnlistedCredit instead.
            response.Credits
                .Where(credit => !credit.Unlisted)
                .Select(credit => new PlatformCredit(credit.DocumentNo, credit.SapDocNum, Math.Abs(credit.Amount), credit.FiledByRevMax))
                .ToList(),
            response.Detail,
            Math.Abs(response.UnlistedCredit));
    }
}
