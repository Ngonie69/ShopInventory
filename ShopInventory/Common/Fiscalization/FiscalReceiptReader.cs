using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ShopInventory.Configuration;
using ShopInventory.Models.Revmax;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Common.Fiscalization;

/// <summary>
/// Asks the fiscal device in force what it holds for one SAP document.
/// </summary>
/// <remarks>
/// The read-back counterpart to <see cref="IFiscalizationService"/>, and it exists for the same
/// reason: which device answers is decided by <c>Fiscalisation:Provider</c>, and every status sync,
/// invoice read and PDF must follow the device that actually filed the receipt. Reading the dormant
/// platform while REVMax does the filing reports every invoice as un-fiscalised.
/// </remarks>
public interface IFiscalReceiptReader
{
    /// <summary>
    /// Looks a document up by its SAP document number.
    /// </summary>
    /// <returns>
    /// A snapshot when the device answered — which may say the document is not fiscalised. Null when
    /// the lookup itself failed, which is different: "we could not find out" must not be recorded as
    /// "not fiscalised".
    /// </returns>
    Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken);

    /// <summary>
    /// Looks a document up by its SAP document number, knowing the earliest date its receipt could carry.
    /// </summary>
    /// <param name="docNum">The SAP document number.</param>
    /// <param name="receiptType">The kind of receipt asked about.</param>
    /// <param name="logger">For a failed look-up.</param>
    /// <param name="cancellationToken">Cancels the look-up.</param>
    /// <param name="notFiledBefore">
    /// The earliest date a receipt for this document could have been filed: the document's own date, or
    /// the earliest receipt date the caller would accept. Null when unknown. It lets a reader skip a
    /// device that stopped filing before then (<see cref="RevmaxSettings.LastFilingDate"/>).
    /// </param>
    /// <returns>As <see cref="TryLookupAsync(int, ReceiptType, ILogger, CancellationToken)"/>.</returns>
    Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        DateTime? notFiledBefore,
        ILogger logger,
        CancellationToken cancellationToken)
        => TryLookupAsync(docNum, receiptType, logger, cancellationToken);
}

/// <summary>Reads a SAP document date for <see cref="IFiscalReceiptReader"/>.</summary>
internal static class FiscalReceiptDocumentDate
{
    /// <summary>A SAP document date (<c>yyyy-MM-dd</c>, as the Service Layer sends it), or null.</summary>
    public static DateTime? From(string? docDate)
        => DateTime.TryParse(docDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
}

/// <summary>Read-back against the in-house Fiscalisation platform.</summary>
internal sealed class PlatformFiscalReceiptReader : IFiscalReceiptReader
{
    private readonly IFiscalisationApiClient _client;
    private readonly IFiscalDeviceConfigCache _configCache;

    public PlatformFiscalReceiptReader(
        IFiscalisationApiClient client,
        IFiscalDeviceConfigCache configCache)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _configCache = configCache ?? throw new ArgumentNullException(nameof(configCache));
    }

    public Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken)
        => FiscalReceiptLookup.TryLookupAsync(
            _client, _configCache, docNum, receiptType, logger, cancellationToken);
}

/// <summary>
/// Read-back against the platform first and then REVMax, for while REVMax still holds receipts filed
/// before the platform took over.
/// </summary>
/// <remarks>
/// The platform alone would answer "not fiscalised" for every invoice REVMax filed that has no row in
/// our log. The REVMax vendor's SAP add-on files invoices like that, and the status sync records the
/// answer permanently as a "Not Fiscalised" row with a Fiscalise button beside it. So a platform "no"
/// is passed on only once REVMax has said no too. If REVMax cannot be asked, the answer is "could not
/// find out", and nothing is recorded.
///
/// An invoice whose receipt could not have been filed until two days after
/// <see cref="RevmaxSettings.LastFilingDate"/> is not taken to REVMax: REVMax filed no invoice after that
/// day, so the platform's answer is the whole answer. The filing path draws the same line
/// (<see cref="RevmaxHistoryFiscalizationService"/>). Without it, on 2026-11-30, with REVMax
/// switched off, the receipt pick-up stopped on invoice 816586 for nine hours, and every invoice the
/// platform had not fiscalised read as "could not find out". A credit note is always asked about, because
/// REVMax still credits its own receipts after that day.
/// </remarks>
internal sealed class RevmaxHistoryFiscalReceiptReader : IFiscalReceiptReader
{
    private readonly IFiscalReceiptReader _platform;
    private readonly IFiscalReceiptReader _revmax;
    private readonly DateTime? _lastFilingDate;

    public RevmaxHistoryFiscalReceiptReader(
        IFiscalReceiptReader platform,
        IFiscalReceiptReader revmax,
        DateTime? lastFilingDate = null)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _revmax = revmax ?? throw new ArgumentNullException(nameof(revmax));
        _lastFilingDate = lastFilingDate;
    }

    public Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken)
        => TryLookupAsync(docNum, receiptType, notFiledBefore: null, logger, cancellationToken);

    public async Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        DateTime? notFiledBefore,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var platform = await _platform.TryLookupAsync(docNum, receiptType, logger, cancellationToken);

        if (platform is null or { IsFiscalised: true } || !MayBeOnRevmax(receiptType, notFiledBefore))
        {
            return platform;
        }

        var revmax = await _revmax.TryLookupAsync(docNum, receiptType, logger, cancellationToken);

        return revmax is null or { IsFiscalised: true } ? revmax : platform;
    }

    /// <summary>Whether REVMax could hold this document's receipt.</summary>
    /// <remarks>
    /// Yes for anything but an invoice, when no last filing date is configured, and when the date is
    /// unknown. A day's grace is allowed past the last filing day, because an invoice can be dated the day
    /// after it was signed (<c>FiscalLinkVerifier</c> allows the same). A date is compared as it is given,
    /// so a UTC time can only ask REVMax more often: our local day runs ahead of UTC.
    /// </remarks>
    private bool MayBeOnRevmax(ReceiptType receiptType, DateTime? notFiledBefore)
        => receiptType != ReceiptType.FiscalInvoice
           || _lastFilingDate is not { } lastFilingDate
           || notFiledBefore is not { } earliest
           || earliest.Date <= lastFilingDate.Date.AddDays(1);
}

/// <summary>Read-back against the REVMax device.</summary>
/// <remarks>
/// REVMax composes the QR code and verification code itself and returns them on the response, so
/// unlike the platform path there is nothing to derive locally and no device configuration to fetch.
/// </remarks>
internal sealed class RevmaxFiscalReceiptReader : IFiscalReceiptReader
{
    private readonly IRevmaxClient _client;
    private readonly RevmaxSettings _settings;

    public RevmaxFiscalReceiptReader(IRevmaxClient client, RevmaxSettings settings)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public async Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!_settings.Enabled)
        {
            return null;
        }

        InvoiceResponse? response;

        try
        {
            response = await _client.GetInvoiceAsync(
                docNum.ToString(CultureInfo.InvariantCulture), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (RevmaxReachability.IsNoAnswer(ex))
        {
            // The client logs the outage itself, once. One line here, not the stack: on 2026-11-30 this
            // warning carried a full stack 191 times, most of them for refusals the client threw itself.
            logger.LogInformation(
                "Fiscal receipt lookup for {ReceiptType} {DocNum} got no answer from REVMax: {Error}",
                receiptType,
                docNum,
                ex.GetBaseException().Message);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Fiscal receipt lookup failed for {ReceiptType} {DocNum}", receiptType, docNum);
            return null;
        }

        if (response is null)
        {
            // No answer at all is a failed lookup, not an absent receipt.
            return null;
        }

        if (!response.Success
            && response.Message?.Contains("not found", StringComparison.OrdinalIgnoreCase) != true)
        {
            // The device's busy state ("Init error -1") comes back in the same shape as "Invoice not
            // Found" (Code "0", no data). Only the second is an answer. Recording the first as "not
            // fiscalised" writes a permanent row that the status sync never revisits.
            logger.LogWarning(
                "REVMax did not say whether it holds {ReceiptType} {DocNum} (Code {Code}: {Message}).",
                receiptType,
                docNum,
                response.Code,
                response.Message);
            return null;
        }

        if (!response.Success || !IsOurReceipt(response, docNum, receiptType, logger))
        {
            // REVMax answered "Invoice not Found", or found a receipt that is not ours to claim —
            // either way our device holds nothing for this document, a real, usable "not fiscalised".
            return NotFiscalised(response);
        }

        var data = response.Data;

        return new FiscalReceiptSnapshot(
            IsFiscalised: true,
            ReceiptGlobalNo: data is not null && data.ReceiptGlobalNo is > 0 and <= int.MaxValue
                ? (int)data.ReceiptGlobalNo
                : null,
            QrCode: NullIfBlank(response.QRcode),
            VerificationCode: NullIfBlank(response.VerificationCode),
            DeviceSerialNumber: NullIfBlank(response.DeviceSerialNumber) ?? NullIfBlank(data?.DeviceSerial),
            DeviceId: NullIfBlank(response.DeviceID),
            FiscalDay: NullIfBlank(response.FiscalDay),
            TimestampUtc: ParseReceiptDate(data?.ReceiptDate),
            RawResponseJson: Serialize(response));
    }

    /// <summary>
    /// Whether the receipt REVMax answered with is our device's, and the kind that was asked about.
    /// </summary>
    /// <remarks>
    /// The read-back half of <c>RevmaxFiscalizationService.IsOurReceipt</c>, and it has to ask the
    /// same question: <c>GetInvoice</c> is not scoped to our device. The box serves several, answers a
    /// number with whichever device's receipt carries it, and reports one serial for all of them, so
    /// <c>DeviceID</c> is the only discriminator. The filing path checked it; this path did not, so the
    /// status backfill and the invoice PDF could adopt another device's receipt as ours. The case that
    /// surfaced it: invoice 776179 (SPA059 USD, 2026-09-17) read "Fiscalised" on receipt 8406 — far
    /// outside our device's ~220000 sequence — with no QR and no verification code, so its PDF printed
    /// no fiscal block.
    ///
    /// Answering "not fiscalised" here matches what the filing path does with the same receipt: it
    /// ignores it and files, and the device's own per-device duplicate check still catches a genuine
    /// repeat.
    /// </remarks>
    private bool IsOurReceipt(
        InvoiceResponse response,
        int docNum,
        ReceiptType receiptType,
        ILogger logger)
    {
        var ourDeviceId = _settings.DefaultRefDeviceId.ToString(CultureInfo.InvariantCulture);

        if (!string.Equals(response.DeviceID?.Trim(), ourDeviceId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "REVMax holds a receipt numbered {DocNum}, but it belongs to device {OwningDeviceId}, "
                    + "not ours ({OurDeviceId}). Reading {ReceiptType} {DocNum} as not fiscalised.",
                docNum,
                response.DeviceID ?? "(none)",
                ourDeviceId,
                receiptType,
                docNum);
            return false;
        }

        var heldType = response.Data?.ReceiptType;

        if (!string.Equals(heldType, receiptType.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "REVMax holds receipt {DocNum} on our device, but it is a {HeldType} where a "
                    + "{ReceiptType} was asked about. Reading it as not fiscalised.",
                docNum,
                heldType ?? "(none)",
                receiptType);
            return false;
        }

        return true;
    }

    private static FiscalReceiptSnapshot NotFiscalised(InvoiceResponse response)
        => new(
            IsFiscalised: false,
            ReceiptGlobalNo: null,
            QrCode: null,
            VerificationCode: null,
            DeviceSerialNumber: null,
            DeviceId: null,
            FiscalDay: null,
            TimestampUtc: DateTime.UtcNow,
            RawResponseJson: Serialize(response));

    /// <summary>
    /// The receipt's own timestamp, falling back to now when it cannot be read.
    /// </summary>
    /// <remarks>
    /// Unspecified kinds are treated as local, not UTC: the device reports its own wall clock, and
    /// stamping a CAT timestamp as UTC would date every receipt two hours early.
    /// </remarks>
    private static DateTime ParseReceiptDate(string? receiptDate)
    {
        if (string.IsNullOrWhiteSpace(receiptDate)
            || !DateTime.TryParse(
                receiptDate,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return DateTime.UtcNow;
        }

        return parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Serialize(object? value)
        => value is null ? null : JsonSerializer.Serialize(value);
}
