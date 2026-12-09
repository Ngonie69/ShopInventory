using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.SyncFiscalTransaction;
using ShopInventory.Mappings;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.CreditNotes;

/// <summary>
/// Fiscalises a credit memo that is already in SAP, and records what happened.
/// </summary>
/// <remarks>
/// One routine for every caller that holds a SAP credit memo and owes ZIMRA its receipt: the approval
/// add, which fiscalises the memo it has just created, and <see cref="SapCreditNoteFiscalisationSweep"/>,
/// which fiscalises the ones keyed straight into SAP. Two copies of this would be two answers to which
/// receipt a credit reverses, and a credit note filed against the wrong original cannot be withdrawn.
///
/// Nothing here can fail its caller. The memo is already in SAP; every failure becomes a fiscal
/// transaction row (which the lists and the console read) and, where the caller asks, an Exception
/// Center incident.
/// </remarks>
public sealed class SapCreditNoteFiscaliser(
    ApplicationDbContext context,
    ISAPServiceLayerClient sap,
    IFiscalizationService fiscalizationService,
    ISender sender,
    IOptions<FiscalisationSettings> fiscalisationSettings,
    ILogger<SapCreditNoteFiscaliser> logger)
{
    private const string FiscalDocumentType = "CreditNote";

    /// <param name="creditNote">The memo, as SAP holds it.</param>
    /// <param name="caller">Who is fiscalising it, for the record.</param>
    /// <param name="cancellationToken">Cancels the reads before the submission.</param>
    /// <param name="originalInvoice">
    /// The invoice <see cref="SapCreditNoteOriginalInvoice"/> already picked for this memo, when the caller
    /// has it; it is then not picked again.
    /// </param>
    public async Task<SapCreditNoteFiscalisationOutcome> FiscaliseAsync(
        SAPCreditNote creditNote,
        SapCreditNoteFiscalisationCaller caller,
        CancellationToken cancellationToken,
        Invoice? originalInvoice = null)
    {
        var document = creditNote.ToFiscalDocument(creditNote.Comments);

        var customer = new CustomerFiscalDetails { CustomerName = creditNote.CardName };

        FiscalizationResult result;
        string? originalInvoiceNumber = null;

        try
        {
            // The receipt being reversed is filed under the invoice's DocNum — or, for a sale fiscalised
            // before SAP, under the sale's own reference — never under the BaseEntry this used to send.
            var original = await ResolveOriginalReceiptAsync(creditNote, originalInvoice, cancellationToken);

            if (original.InvoiceNumber is not { } resolved)
            {
                var skipped = $"Fiscalisation skipped: {original.Refusal}";

                logger.LogWarning(
                    "Not fiscalising credit note {DocNum} ({Caller}): {Refusal}",
                    creditNote.DocNum, caller.Description, original.Refusal);

                // Recorded, so the console lists the memo as still owing a receipt and says why. Without
                // the row it is simply absent from everything that counts what ZIMRA is owed.
                await TryRecordFiscalTransactionAsync(
                    creditNote, document, null, new FiscalizationResult { Success = false, Message = skipped }, caller);

                await CaptureIncidentAsync(creditNote, caller.CaptureIncidents, skipped);

                return SapCreditNoteFiscalisationOutcome.Refused(skipped);
            }

            originalInvoiceNumber = resolved;
            result = await fiscalizationService.FiscalizeCreditNoteAsync(
                document, resolved, customer, caller.RaisedBy, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Only the reads before the submission throw — the fiscalisation services turn everything
            // from the submission itself into a result — so nothing was filed.
            logger.LogError(
                exception, "Error fiscalising credit note {DocNum} ({Caller})", creditNote.DocNum, caller.Description);

            if (!FiscalNoAnswer.IsNoAnswer(exception))
            {
                await TryRecordFiscalTransactionAsync(
                    creditNote,
                    document,
                    originalInvoiceNumber,
                    new FiscalizationResult { Success = false, Message = exception.Message },
                    caller);
            }

            await CaptureIncidentAsync(creditNote, caller.CaptureIncidents, exception.Message);

            return SapCreditNoteFiscalisationOutcome.Threw(exception);
        }

        // Nothing was sent: the memo is dated on or before REVMax's last filing day and was held back, or
        // the platform is in a dry run. There is nothing to record — a "Failed" row would read as an
        // attempt — and the next pass asks again.
        if (result.ErrorCode == RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode
            || (result.Skipped && !result.Success))
        {
            await CaptureIncidentAsync(creditNote, caller.CaptureIncidents, result.Message);
            return SapCreditNoteFiscalisationOutcome.Filed(result);
        }

        await TryRecordFiscalTransactionAsync(creditNote, document, originalInvoiceNumber, result, caller);

        if (!result.Success && !result.Skipped)
        {
            // An unresolved outcome is always worth a person's look, whoever asked: it is the one case
            // where the next step must be a lookup and never another submission. So is a note the platform
            // refused for what it says: no later attempt changes the answer, so there is nothing to wait for.
            await CaptureIncidentAsync(
                creditNote,
                caller.CaptureIncidents || result.RequiresReconciliation || FiscalDocumentRefusal.Is(result),
                result.Message ?? "Fiscalisation failed for the credit note.");
        }

        return SapCreditNoteFiscalisationOutcome.Filed(result);
    }

    /// <summary>
    /// The number the fiscal device holds the reversed invoice's receipt under.
    /// </summary>
    /// <remarks>
    /// See <see cref="CreditNoteOriginalReceipt"/>. The invoice is picked by
    /// <see cref="SapCreditNoteOriginalInvoice"/>, the fiscal platform's rule — the customer's invoice named
    /// in Customer Ref. No., else its lines' one base invoice — and read, because the receipt is filed under
    /// its DocNum and its remarks say whether it was reposted.
    /// </remarks>
    private async Task<CreditNoteOriginalReceiptNumber> ResolveOriginalReceiptAsync(
        SAPCreditNote creditNote,
        Invoice? originalInvoice,
        CancellationToken cancellationToken)
    {
        var invoice = originalInvoice;
        if (invoice is null)
        {
            var original = await SapCreditNoteOriginalInvoice.ResolveAsync(sap, creditNote, cancellationToken);
            if (original.Invoice is null)
            {
                return CreditNoteOriginalReceiptNumber.Refused(original.Refusal!);
            }

            invoice = original.Invoice;
        }

        return await CreditNoteOriginalReceipt.ResolveAsync(
            context, invoice.DocNum, invoice.Comments, fiscalisationSettings.Value, cancellationToken);
    }

    /// <summary>
    /// The fiscal transaction row is what the Credit Notes list reads to say "Fiscalised"; without it a
    /// perfectly fiscalised document shows as owed a receipt.
    /// </summary>
    private async Task TryRecordFiscalTransactionAsync(
        SAPCreditNote creditNote,
        InvoiceDto document,
        string? originalInvoiceNumber,
        FiscalizationResult result,
        SapCreditNoteFiscalisationCaller caller)
    {
        try
        {
            var timestampUtc = DateTime.UtcNow;
            var recorded = await sender.Send(
                new SyncFiscalTransactionCommand(
                    new SyncFiscalTransactionRequest
                    {
                        ClientTransactionId = $"{caller.ClientTransactionIdPrefix}-{creditNote.DocNum}-{timestampUtc:yyyyMMddHHmmssfffffff}",
                        TimestampUtc = timestampUtc,
                        DocNum = creditNote.DocNum,
                        DocumentType = FiscalDocumentType,
                        Status = FiscalTransactionStatus.Of(result),
                        Message = result.RequiresReconciliation
                            ? FiscalOutcomeMessages.MarkUnresolved(result.Message)
                            : FiscalDocumentRefusal.Is(result)
                                ? FiscalDocumentRefusal.Mark(result.Message)
                                : result.Message,
                        VerificationCode = result.VerificationCode,
                        QRCode = result.QRCode,
                        DeviceSerialNumber = result.DeviceSerial,
                        FiscalDay = result.FiscalDayNo,
                        ReceiptGlobalNo = int.TryParse(result.ReceiptGlobalNo, out var receiptNo) && receiptNo > 0 ? receiptNo : null,
                        CardCode = creditNote.CardCode,
                        CardName = creditNote.CardName,
                        DocTotal = document.DocTotal,
                        VatSum = document.VatSum,
                        Currency = creditNote.DocCurrency,
                        OriginalInvoiceNumber = string.IsNullOrWhiteSpace(originalInvoiceNumber) ? null : originalInvoiceNumber,
                        RawRequest = JsonSerializer.Serialize(new { Document = document }),
                        RawResponse = JsonSerializer.Serialize(result),
                        SourceSystem = caller.SourceSystem
                    },
                    caller.UserId,
                    caller.Username),
                CancellationToken.None);

            if (recorded.IsError)
            {
                logger.LogWarning(
                    "Fiscal transaction for credit note {DocNum} was not recorded: {Errors}",
                    creditNote.DocNum,
                    string.Join("; ", recorded.Errors.Select(error => error.Description)));
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Fiscal transaction for credit note {DocNum} was not recorded", creditNote.DocNum);
        }
    }

    private Task CaptureIncidentAsync(SAPCreditNote creditNote, bool capture, string? message) =>
        capture
            ? CreditNoteFiscalisationIncidents.CaptureAsync(
                context, logger, $"SAP-CN-{creditNote.DocNum}", creditNote.DocNum, creditNote.CardCode ?? string.Empty,
                message ?? "Fiscalisation failed for the credit note.", CancellationToken.None)
            : Task.CompletedTask;
}

/// <summary>Who is fiscalising a SAP credit memo, as its fiscal transaction row and log lines record it.</summary>
/// <param name="SourceSystem">The fiscal transaction row's source.</param>
/// <param name="ClientTransactionIdPrefix">Prefixes the row's client transaction id.</param>
/// <param name="Description">Names the caller in log lines.</param>
/// <param name="CaptureIncidents">
/// Whether a failure raises an Exception Center incident. An unresolved outcome always does.
/// </param>
/// <param name="UserId">Who the row is recorded against, when a person asked.</param>
/// <param name="Username">That person's username.</param>
/// <param name="RaisedBy">
/// Who raised the credit note, named to the platform as its operator. Only for a credit note ShopInventory raised;
/// null for one keyed into SAP, so the platform names the SAP user who created it.
/// </param>
public sealed record SapCreditNoteFiscalisationCaller(
    string SourceSystem,
    string ClientTransactionIdPrefix,
    string Description,
    bool CaptureIncidents,
    string? UserId = null,
    string? Username = null,
    FiscalReceiptOperator? RaisedBy = null);

/// <summary>What became of one attempt to fiscalise a SAP credit memo.</summary>
/// <param name="Result">The fiscal service's answer, when it was asked.</param>
/// <param name="Refusal">Why it was not asked, when the original receipt could not be named.</param>
/// <param name="Exception">What stopped it before the submission, when something did.</param>
public sealed record SapCreditNoteFiscalisationOutcome(
    FiscalizationResult? Result,
    string? Refusal,
    Exception? Exception)
{
    public static SapCreditNoteFiscalisationOutcome Filed(FiscalizationResult result) => new(result, null, null);

    public static SapCreditNoteFiscalisationOutcome Refused(string refusal) => new(null, refusal, null);

    public static SapCreditNoteFiscalisationOutcome Threw(Exception exception) => new(null, null, exception);
}
