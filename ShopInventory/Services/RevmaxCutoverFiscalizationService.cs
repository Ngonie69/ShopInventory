using System.Globalization;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Services;

/// <summary>
/// Fiscalises through the platform, and holds back anything REVMax may already have filed before the cut-over.
/// </summary>
/// <remarks>
/// <para>
/// What <see cref="IFiscalizationService"/> resolves to while <see cref="RevmaxCutoverSettings.LastFilingDate"/>
/// is set. It decorates <see cref="FiscalizationService"/> and adds one rule: a SAP document dated on or before
/// REVMax's last filing day, or a pre-SAP sale created on or before it, is not filed on the platform. REVMax
/// filed everything until the cut-over, and the platform knows nothing about those receipts: its duplicate check
/// covers only its own archive, so filing such a document would sign a second receipt, and a fiscal receipt
/// cannot be withdrawn.
/// </para>
/// <para>
/// REVMax itself is never asked. Its code was removed on 2026-12-08, and Kefalos asked ZIMRA to deregister its
/// device, 22862. A held-back document answers with <see cref="HistoryUnavailableErrorCode"/>, the code it
/// carried before REVMax's code was removed, so every caller still reads it as "nothing was sent and nothing
/// was recorded". Everything dated after the last filing day goes straight to
/// the platform, credit notes included: a credit note whose original the platform does not hold is refused
/// there (RCPT032), in its own words.
/// </para>
/// </remarks>
public sealed class RevmaxCutoverFiscalizationService(
    FiscalizationService platform,
    IOptions<RevmaxCutoverSettings> cutoverOptions,
    ILogger<RevmaxCutoverFiscalizationService> logger) : IFiscalizationService
{
    /// <summary>The error code for a filing held back because REVMax may already hold the document.</summary>
    /// <remarks>Kept as it was: rows and incidents recorded under it are still read by this code.</remarks>
    public const string HistoryUnavailableErrorCode = "REVMAX_HISTORY_UNAVAILABLE";

    /// <summary>
    /// Whether the platform files through this service rather than the plain platform one.
    /// </summary>
    /// <remarks>Only while a last filing date says which documents REVMax may hold.</remarks>
    public static bool IsNeeded(RevmaxCutoverSettings settings) => settings.LastFilingDate is not null;

    public async Task<FiscalizationResult> FiscalizeInvoiceAsync(
        InvoiceDto invoice,
        CustomerFiscalDetails? customerDetails = null,
        FiscalReceiptOperator? raisedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        return MayBeOnRevmax(invoice.DocDate)
            ? HeldBack(invoice.DocNum.ToString(CultureInfo.InvariantCulture))
            : await platform.FiscalizeInvoiceAsync(invoice, customerDetails, raisedBy, cancellationToken);
    }

    /// <remarks>
    /// Straight to the platform. A pre-SAP sale's first attempt is always new. Every later attempt comes
    /// through <see cref="FindPreSapReceiptAsync"/> first, and that is where a sale from before the cut-over
    /// is held back.
    /// </remarks>
    public Task<FiscalizationResult> FiscalizePreSapInvoiceAsync(
        InvoiceDto invoice,
        string externalReference,
        CustomerFiscalDetails? customerDetails = null,
        IReadOnlyList<FiscalPayment>? payments = null,
        ReceiptPrintForm printForm = ReceiptPrintForm.InvoiceA4,
        FiscalReceiptSource? source = null,
        CancellationToken cancellationToken = default)
        => platform.FiscalizePreSapInvoiceAsync(
            invoice, externalReference, customerDetails, payments, printForm, source, cancellationToken);

    public async Task<FiscalizationResult> FiscalizeCreditNoteAsync(
        InvoiceDto creditNote,
        string originalInvoiceNumber,
        CustomerFiscalDetails? customerDetails = null,
        FiscalReceiptOperator? raisedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(creditNote);

        return MayBeOnRevmax(creditNote.DocDate)
            ? HeldBack(creditNote.DocNum.ToString(CultureInfo.InvariantCulture))
            : await platform.FiscalizeCreditNoteAsync(
                creditNote, originalInvoiceNumber, customerDetails, raisedBy, cancellationToken);
    }

    /// <remarks>The platform's answer: nothing here can ask REVMax what it holds.</remarks>
    public Task<bool> IsInvoiceFiscalizedAsync(
        string invoiceNumber,
        CancellationToken cancellationToken = default)
        => platform.IsInvoiceFiscalizedAsync(invoiceNumber, cancellationToken);

    /// <remarks>
    /// Null only when the platform says plainly it holds nothing and the sale was created after REVMax's last
    /// filing day. A sale REVMax may have signed throws, as a platform that cannot be asked does: it cannot be
    /// asked, so the sale stays unsigned for a person to look up rather than being signed a second time. A
    /// creation time is compared by its UTC date; our local day runs ahead of UTC, so a sale created on or
    /// before the last filing day in local time is always on or before it in UTC too.
    /// </remarks>
    public async Task<FiscalizationResult?> FindPreSapReceiptAsync(
        string externalReference,
        DateTime createdAtUtc,
        CancellationToken cancellationToken = default)
    {
        var onPlatform = await platform.FindPreSapReceiptAsync(externalReference, createdAtUtc, cancellationToken);
        if (onPlatform is not null || !MayBeOnRevmax(createdAtUtc))
        {
            return onPlatform;
        }

        throw new InvalidOperationException(
            $"Not signing sale {externalReference}. It was created on or before REVMax's last filing day, "
            + "so REVMax may already have signed it, and REVMax is retired, so it cannot be asked. "
            + "Signing it on the platform might issue a second receipt. Check REVMax's records for it first.");
    }

    /// <remarks>The platform's archive only.</remarks>
    public Task<FiscalisedReceiptRecordDto?> GetArchivedPreSapReceiptAsync(
        string externalReference,
        CancellationToken cancellationToken = default)
        => platform.GetArchivedPreSapReceiptAsync(externalReference, cancellationToken);

    /// <summary>
    /// Whether a document of this date could have been filed on REVMax.
    /// </summary>
    /// <remarks>
    /// Yes when no last filing date is configured, and when the date cannot be read: holding a document back
    /// that did not need it costs a person a look, filing one that did costs a duplicate receipt.
    /// </remarks>
    private bool MayBeOnRevmax(string? documentDate)
    {
        if (cutoverOptions.Value.LastFilingDate is null)
        {
            return true;
        }

        return !DateTime.TryParse(
                   documentDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
               || MayBeOnRevmax(parsed);
    }

    /// <summary>Whether a document of this date or creation time could have been filed on REVMax.</summary>
    private bool MayBeOnRevmax(DateTime date)
    {
        var lastFilingDate = cutoverOptions.Value.LastFilingDate;

        return lastFilingDate is null || date.Date <= lastFilingDate.Value.Date;
    }

    private FiscalizationResult HeldBack(string documentNumber)
    {
        var message =
            $"Not fiscalising {documentNumber}. It is dated on or before REVMax's last filing day, so REVMax may "
            + "already have filed it, and REVMax is retired, so it cannot be asked. Filing it on the platform "
            + "might sign a second receipt, and a fiscal receipt cannot be withdrawn. Check REVMax's records for "
            + "it before it is fiscalised any other way.";

        logger.LogWarning("{Message}", message);

        return new FiscalizationResult
        {
            Success = false,
            InvoiceNumber = documentNumber,
            ErrorCode = HistoryUnavailableErrorCode,
            Message = message
        };
    }
}
