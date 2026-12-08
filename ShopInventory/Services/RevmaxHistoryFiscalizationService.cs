using System.Globalization;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Services;

/// <summary>
/// Fiscalises through the platform, and never files twice what REVMax may already have filed.
/// </summary>
/// <remarks>
/// <para>
/// This is what <see cref="FiscalisationProvider.Platform"/> resolves to while <c>Revmax:Enabled</c> stays
/// on, or while <see cref="RevmaxSettings.LastFilingDate"/> is set. It files every new document on the
/// platform. Before it does, it checks REVMax for the documents
/// REVMax might already hold. The platform knows nothing about those receipts. Its duplicate check covers
/// only its own archive, so without this step an old invoice would read "Not Fiscalised", offer a
/// Fiscalise button, and file a second receipt when pressed. The same goes for a till sale left pending
/// at the switch-over.
/// </para>
/// <para>
/// A credit note goes to wherever its original lives. Only REVMax can credit a REVMax receipt. The
/// platform refuses an original it has not archived (RCPT032), and ZIMRA links a credit note to its
/// original through the device chain the original sits on.
/// </para>
/// <para>
/// REVMax is asked only where the answer could be yes. It is a device on its way out, and a lookup
/// that cannot reach it has to stop the filing rather than be read as "not there". Asking it about
/// every new invoice would turn a REVMax outage into a fiscalisation outage.
/// <see cref="RevmaxSettings.LastFilingDate"/> is what makes that possible.
/// </para>
/// <para>
/// <c>Revmax:Enabled</c> false retires REVMax, and this service stays in place while
/// <see cref="RevmaxSettings.LastFilingDate"/> is set. REVMax is then never asked anything. A document
/// dated on or before the last filing day is still held back, because REVMax may hold it and nothing can
/// ask any more; it is the same answer as when REVMax does not answer, without the wait. A credit note
/// whose original the platform does not hold goes to the platform, which refuses it (RCPT032) and names
/// the reason, rather than waiting on a device that can no longer credit anything. Kefalos asked ZIMRA in
/// December 2026 to deregister REVMax's device, 22862.
/// </para>
/// </remarks>
public sealed class RevmaxHistoryFiscalizationService(
    FiscalizationService platform,
    RevmaxFiscalizationService revmax,
    IOptions<RevmaxSettings> revmaxOptions,
    ILogger<RevmaxHistoryFiscalizationService> logger) : IFiscalizationService
{
    /// <summary>The error code for a filing held back because REVMax could not be asked first.</summary>
    public const string HistoryUnavailableErrorCode = "REVMAX_HISTORY_UNAVAILABLE";

    /// <summary>
    /// Whether the platform files through this service rather than the plain platform one.
    /// </summary>
    /// <remarks>
    /// While REVMax is in use, and after it is retired while a last filing date still says which
    /// documents it may hold. Only with both gone is there nothing left to hold back.
    /// </remarks>
    public static bool IsNeeded(RevmaxSettings settings) => settings.Enabled || settings.LastFilingDate is not null;

    public async Task<FiscalizationResult> FiscalizeInvoiceAsync(
        InvoiceDto invoice,
        CustomerFiscalDetails? customerDetails = null,
        FiscalReceiptOperator? raisedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        var invoiceNumber = invoice.DocNum.ToString(CultureInfo.InvariantCulture);

        if (MayBeOnRevmax(invoice.DocDate))
        {
            if (Retired)
            {
                return HeldBackForRetiredRevmax(invoiceNumber);
            }

            var held = await revmax.LookUpOwnReceiptAsync(
                invoiceNumber, RevmaxFiscalizationService.InvoiceReceiptType, cancellationToken);

            if (Settled(held, invoiceNumber) is { } settled)
            {
                return settled;
            }
        }

        return await platform.FiscalizeInvoiceAsync(invoice, customerDetails, raisedBy, cancellationToken);
    }

    /// <remarks>
    /// Straight to the platform. A pre-SAP sale's first attempt is always new. Every later attempt comes
    /// through <see cref="FindPreSapReceiptAsync"/> first, and that is where REVMax is asked.
    /// </remarks>
    public Task<FiscalizationResult> FiscalizePreSapInvoiceAsync(
        InvoiceDto invoice,
        string externalReference,
        CustomerFiscalDetails? customerDetails = null,
        MoneyType? paymentType = null,
        ReceiptPrintForm printForm = ReceiptPrintForm.InvoiceA4,
        FiscalReceiptSource? source = null,
        CancellationToken cancellationToken = default)
        => platform.FiscalizePreSapInvoiceAsync(
            invoice, externalReference, customerDetails, paymentType, printForm, source, cancellationToken);

    public async Task<FiscalizationResult> FiscalizeCreditNoteAsync(
        InvoiceDto creditNote,
        string originalInvoiceNumber,
        CustomerFiscalDetails? customerDetails = null,
        FiscalReceiptOperator? raisedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(creditNote);

        var creditNoteNumber = creditNote.DocNum.ToString(CultureInfo.InvariantCulture);

        if (MayBeOnRevmax(creditNote.DocDate))
        {
            if (Retired)
            {
                return HeldBackForRetiredRevmax(creditNoteNumber);
            }

            var held = await revmax.LookUpOwnReceiptAsync(
                creditNoteNumber, RevmaxFiscalizationService.CreditNoteReceiptType, cancellationToken);

            if (Settled(held, creditNoteNumber) is { } settled)
            {
                return settled;
            }
        }

        // No original named: the platform recovers the link from SAP's BaseEntry, and an original REVMax
        // filed cannot be recovered that way by anything here either.
        if (string.IsNullOrWhiteSpace(originalInvoiceNumber))
        {
            return await platform.FiscalizeCreditNoteAsync(
                creditNote, originalInvoiceNumber, customerDetails, raisedBy, cancellationToken);
        }

        // The platform is asked first because it holds everything filed since the switch. That way a
        // credit against a new invoice never depends on REVMax answering. Once REVMax is retired the
        // platform takes every credit: nothing here can credit a REVMax receipt any more, and the platform
        // refuses an original it does not hold (RCPT032) in its own words.
        if (Retired || await platform.IsInvoiceFiscalizedAsync(originalInvoiceNumber, cancellationToken))
        {
            return await platform.FiscalizeCreditNoteAsync(
                creditNote, originalInvoiceNumber, customerDetails, raisedBy, cancellationToken);
        }

        var original = await revmax.LookUpOwnReceiptAsync(
            originalInvoiceNumber, RevmaxFiscalizationService.InvoiceReceiptType, cancellationToken);

        switch (original.Outcome)
        {
            case RevmaxReceiptLookupOutcome.Found:
                logger.LogInformation(
                    "Crediting {CreditNoteNumber} on REVMax: its original invoice {OriginalInvoiceNumber} "
                    + "was filed there, and only that device can reverse it.",
                    creditNoteNumber,
                    originalInvoiceNumber);

                return await revmax.FiscalizeCreditNoteAsync(
                    creditNote, originalInvoiceNumber, customerDetails, cancellationToken: cancellationToken);

            case RevmaxReceiptLookupOutcome.Unknown:
                return HeldBack(
                    creditNoteNumber,
                    $"Not fiscalising credit note {creditNoteNumber} yet. Its original invoice "
                    + $"{originalInvoiceNumber} is not on the platform, and REVMax could not be asked "
                    + $"whether it filed it. That answer decides which device can credit the invoice. "
                    + $"{original.Reason}");

            default:
                // Neither holds it. The platform gives the refusal, which names the reason in its own
                // terms, rather than this class guessing at it.
                return await platform.FiscalizeCreditNoteAsync(
                    creditNote, originalInvoiceNumber, customerDetails, raisedBy, cancellationToken);
        }
    }

    public async Task<bool> IsInvoiceFiscalizedAsync(
        string invoiceNumber,
        CancellationToken cancellationToken = default)
    {
        if (await platform.IsInvoiceFiscalizedAsync(invoiceNumber, cancellationToken))
        {
            return true;
        }

        if (Retired)
        {
            return false;
        }

        var held = await revmax.LookUpOwnReceiptAsync(
            invoiceNumber, RevmaxFiscalizationService.InvoiceReceiptType, cancellationToken);

        return held.Outcome == RevmaxReceiptLookupOutcome.Found;
    }

    /// <remarks>
    /// Null only when every device that could hold the sale says plainly it holds nothing. If one cannot
    /// be asked, this throws, as each does alone: the sale is left as it is for the next pass, not signed
    /// a second time. The REVMax half uses the same prefixed number REVMax filed pre-SAP sales under, so
    /// a till sale left pending across the switch-over is found where it was actually signed.
    ///
    /// REVMax is asked only about a sale created on or before its last filing day. Every attempt to sign
    /// a sale comes after the sale reached us, so a sale created later was only ever offered to the
    /// platform. Asking REVMax about it anyway turned a REVMax outage into "the fiscal device could not
    /// be asked" on today's sales.
    ///
    /// Once REVMax is retired, a sale it may have signed throws too. It cannot be asked, so it is the
    /// same answer as an outage, with no end to it: the sale stays unsigned for a person to look up.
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

        if (Retired)
        {
            throw new InvalidOperationException(
                $"Not signing sale {externalReference}. It was created on or before REVMax's last filing day, "
                + "so REVMax may already have signed it, and REVMax is retired, so it cannot be asked. "
                + "Signing it on the platform might issue a second receipt. Check REVMax's records for it first.");
        }

        return await revmax.FindPreSapReceiptAsync(externalReference, createdAtUtc, cancellationToken);
    }

    /// <remarks>The platform's archive only: REVMax keeps none to compare against.</remarks>
    public Task<FiscalisedReceiptRecordDto?> GetArchivedPreSapReceiptAsync(
        string externalReference,
        CancellationToken cancellationToken = default)
        => platform.GetArchivedPreSapReceiptAsync(externalReference, cancellationToken);

    /// <summary>
    /// Whether a document of this date could have been filed on REVMax.
    /// </summary>
    /// <remarks>
    /// Yes when no last filing date is configured, and when the date cannot be read. Asking REVMax when
    /// it was not needed costs one LAN call. Skipping it when it was needed costs a duplicate receipt.
    /// </remarks>
    private bool MayBeOnRevmax(string? documentDate)
    {
        if (revmaxOptions.Value.LastFilingDate is null)
        {
            return true;
        }

        return !DateTime.TryParse(
                   documentDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
               || MayBeOnRevmax(parsed);
    }

    /// <summary>Whether a document of this date or creation time could have been filed on REVMax.</summary>
    /// <remarks>
    /// A creation time is compared by its UTC date. Our local day runs ahead of UTC, so a sale created on
    /// or before the last filing day in local time is always on or before it in UTC too: the UTC
    /// comparison can only ask REVMax more often, never skip a sale it may hold.
    /// </remarks>
    private bool MayBeOnRevmax(DateTime date)
    {
        var lastFilingDate = revmaxOptions.Value.LastFilingDate;

        return lastFilingDate is null || date.Date <= lastFilingDate.Value.Date;
    }

    /// <summary>
    /// The answer to return without filing, or null when REVMax holds nothing and the platform may file.
    /// </summary>
    private FiscalizationResult? Settled(RevmaxReceiptLookup held, string documentNumber) => held.Outcome switch
    {
        RevmaxReceiptLookupOutcome.Found => held.Receipt,
        RevmaxReceiptLookupOutcome.Unknown => HeldBack(
            documentNumber,
            $"Not fiscalising {documentNumber} yet. It is dated on or before REVMax's last filing day, and "
            + $"REVMax could not be asked whether it already filed it. Filing it on the platform might "
            + $"sign a second receipt, and a fiscal receipt cannot be withdrawn. {held.Reason}"),
        _ => null
    };

    /// <summary>
    /// <c>Revmax:Enabled</c> is off: REVMax is never asked anything, and credits nothing.
    /// </summary>
    private bool Retired => !revmaxOptions.Value.Enabled;

    /// <remarks>
    /// The same error code as an outage, because it means the same to every caller: nothing was sent, and
    /// nothing was recorded. Only the message differs, since waiting will not change this answer.
    /// </remarks>
    private FiscalizationResult HeldBackForRetiredRevmax(string documentNumber) => HeldBack(
        documentNumber,
        $"Not fiscalising {documentNumber}. It is dated on or before REVMax's last filing day, so REVMax may "
        + "already have filed it, and REVMax is retired, so it cannot be asked. Filing it on the platform "
        + "might sign a second receipt, and a fiscal receipt cannot be withdrawn. Check REVMax's records for "
        + "it before it is fiscalised any other way.");

    private FiscalizationResult HeldBack(string documentNumber, string message)
    {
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
