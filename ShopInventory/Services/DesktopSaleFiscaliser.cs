using System.Globalization;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Features.FiscalPrintForms;
using ShopInventory.Features.Notifications;
using ShopInventory.Models.Entities;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Services;

/// <summary>
/// Hands one till or vending sale to the fiscalisation platform and records what came back.
/// </summary>
/// <remarks>
/// Shared by the two routes that need it, because they must behave identically: a shop till fiscalises
/// inline so the receipt can print before the customer leaves, and vending fiscalises in the
/// background because nothing is printed and the counter is not waiting. Same call, same result
/// mapping, same refusal to retry what must not be retried — only the timing differs.
///
/// The caller owns the transaction. This mutates the sale and leaves saving to whoever called it, so
/// the inline path can save once alongside the sale itself and the sweep can save per sale.
/// </remarks>
public sealed class DesktopSaleFiscaliser(
    IFiscalizationService fiscalizationService,
    INotificationService notificationService,
    IOptions<TaxSettings> tax,
    IFiscalPrintFormResolver printForms,
    ILogger<DesktopSaleFiscaliser> logger)
{
    /// <summary>
    /// Fiscalises the sale, moving it out of <see cref="DesktopSaleFiscalizationStatus.Pending"/>.
    /// </summary>
    /// <param name="sale">The sale to sign. Mutated in place; the caller saves.</param>
    /// <param name="cancellationToken">Cancellation for the platform call.</param>
    /// <param name="isRetry">
    /// Whether an earlier attempt may already have reached the platform. When true the platform is
    /// asked for an existing receipt first, and one that is found is adopted rather than signed again.
    /// </param>
    public async Task FiscaliseAsync(
        DesktopSaleEntity sale,
        CancellationToken cancellationToken,
        bool isRetry = false)
    {
        var wasUnresolved = sale.FiscalizationRequiresReconciliation;
        var wasBlocked = sale.FiscalizationBlockedAtUtc is not null;

        // Outside the try, deliberately. A previous attempt was made and we never learned its outcome
        // — the process died, the save failed, the request was abandoned — so submitting again could
        // sign a second receipt for one sale, which cannot be withdrawn. If the platform cannot be
        // asked, that has to reach the caller as a failure to CHECK rather than be recorded as a
        // failure to fiscalise: the sale must be left exactly as it was, not marked Failed and not
        // charged an attempt, so the next pass tries the question again.
        if (isRetry)
        {
            var existing = await fiscalizationService.FindPreSapReceiptAsync(
                sale.ExternalReferenceId!, sale.CreatedAt, cancellationToken);

            if (existing is not null)
            {
                sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Success;
                sale.FiscalisedAtUtc = DateTime.UtcNow;
                sale.FiscalReceiptNumber = existing.ReceiptGlobalNo;
                sale.FiscalDayNo = existing.FiscalDayNo;
                // A recovered till sale needs the device's QR and verification code: they are what a
                // reprint puts on the customer's copy. The platform's lookup may not carry them, so a
                // value already on the row is never blanked by one that is absent.
                sale.FiscalQRCode = existing.QRCode ?? sale.FiscalQRCode;
                sale.FiscalVerificationCode = existing.VerificationCode ?? sale.FiscalVerificationCode;
                sale.FiscalDeviceNumber = existing.DeviceSerial ?? sale.FiscalDeviceNumber;
                sale.FiscalizationRequiresReconciliation = false;
                sale.FiscalizationBlockedAtUtc = null;
                sale.FiscalError = null;
                return;
            }

            // A positive "holds nothing". Whatever an earlier attempt left unresolved has now been
            // answered, so the flag no longer describes the sale; this attempt sets it again if it too
            // ends without an answer.
            sale.FiscalizationRequiresReconciliation = false;
        }

        // Set again below if this attempt meets the block too.
        sale.FiscalizationBlockedAtUtc = null;
        sale.FiscalizationAttempts++;

        try
        {
            var invoiceDto = BuildInvoice(sale, sale.Lines, tax.Value);

            // A 48 mm receipt or an A4 invoice, as the partner is set up on Settings → Fiscalisation.
            var printForm = await printForms.ResolveAsync(sale.SourceSystem, sale.CardCode, cancellationToken);

            // The external reference is the invoice number: unique, traceable, and stable across
            // retries, which is what the platform's idempotency key requires. Regenerating it on a
            // retry would sign the same sale twice under two numbers.
            var result = await fiscalizationService.FiscalizePreSapInvoiceAsync(
                invoiceDto,
                sale.ExternalReferenceId!,
                payments: Payments(sale),
                printForm: printForm,
                source: FiscalReceiptSource.ForSale(sale.SourceSystem, sale.WarehouseCode),
                cancellationToken: cancellationToken);

            if (result.Success && !result.Skipped)
            {
                sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Success;
                sale.FiscalisedAtUtc = DateTime.UtcNow;
                sale.FiscalizationRequiresReconciliation = false;
                sale.FiscalReceiptNumber = result.ReceiptGlobalNo;
                sale.FiscalDeviceNumber = result.DeviceSerial;
                sale.FiscalQRCode = result.QRCode;
                sale.FiscalVerificationCode = result.VerificationCode;
                sale.FiscalDayNo = result.FiscalDayNo;
                sale.FiscalError = null;
            }
            else if (result.Skipped)
            {
                sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Skipped;
            }
            else
            {
                sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Failed;
                sale.FiscalError = FitFiscalError(result.Message ?? result.ErrorDetails);

                // The device could not tell us whether the receipt was signed. Submitting blind could
                // sign it a second time, and a duplicate fiscal receipt cannot be withdrawn. So the sale
                // is marked, and nothing sends it again without first asking what the device holds. The
                // sweep asks again after a wait, and the platform refuses the number until it is settled.
                if (result.RequiresReconciliation)
                {
                    sale.FiscalizationRequiresReconciliation = true;
                    sale.FiscalizationUnresolvedAtUtc = DateTime.UtcNow;

                    // Still the same open question, so not another attempt: counting these would spend the
                    // budget the sale needs once it is settled.
                    if (wasUnresolved)
                    {
                        sale.FiscalizationAttempts--;
                    }

                    logger.LogError(
                        "Fiscalisation of desktop sale {ExternalReference} ended without an answer from the "
                        + "device, so it needs reconciliation before it is sent again: {Message}",
                        sale.ExternalReferenceId,
                        sale.FiscalError);
                }
                // Every device was blocked by an earlier receipt, so this one was never sent. That says nothing
                // about the sale, and the block outlasts the whole attempt budget, so it is not an attempt.
                else if (result.DeviceBlocked)
                {
                    sale.FiscalizationBlockedAtUtc = DateTime.UtcNow;
                    sale.FiscalizationAttempts--;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Fiscalization failed for desktop sale {SaleId}", sale.Id);
            sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Failed;
            sale.FiscalError = FitFiscalError(ex.Message);
        }

        // Not again for a sale still waiting on the same answer or the same block: the sweep asks about it every
        // few minutes, and everyone was told the first time.
        var alreadyNotified = (wasUnresolved && sale.FiscalizationRequiresReconciliation)
            || (wasBlocked && sale.FiscalizationBlockedAtUtc is not null);

        if (sale.FiscalizationStatus == DesktopSaleFiscalizationStatus.Failed && !alreadyNotified)
        {
            await NotifyFailedAsync(sale, cancellationToken);
        }
    }

    /// <summary>
    /// How the receipt declares the sale was paid: its tender, or each payment of a split sale with its
    /// amount net of change.
    /// </summary>
    /// <remarks>
    /// A split sale is only declared from its stored payments. One read without them — a caller that left
    /// out <c>Include(s =&gt; s.Payments)</c> — would otherwise be declared as one payment, so it throws, and
    /// the sale is marked Failed for the sweep or a person to send again with its payments read.
    /// </remarks>
    internal static IReadOnlyList<FiscalPayment>? Payments(DesktopSaleEntity sale)
    {
        if (!SalePayments.IsSplit(sale.PaymentMethod))
        {
            return FiscalPayment.OneWay(TenderTypes.ToMoneyType(sale.PaymentMethod));
        }

        if (sale.Payments.Count == 0)
        {
            throw new InvalidOperationException(
                $"Sale {sale.ExternalReferenceId} was paid several ways but its payments were not read, so it "
                + "cannot be declared. Nothing was signed.");
        }

        return SalePayments.Of(sale)
            .Select(payment => new FiscalPayment(
                TenderTypes.ToMoneyType(payment.Tender)
                    ?? throw new InvalidOperationException(
                        $"Sale {sale.ExternalReferenceId} has a payment in '{payment.Tender}', which has no ZIMRA "
                        + "money type. Nothing was signed."),
                payment.Amount))
            .ToList();
    }

    /// <summary>The document a sale's receipt is filed from. The receipt's lines are derived from it.</summary>
    /// <remarks>
    /// Shared with <see cref="Features.DesktopCreditNotes.PlatformDesktopCreditGateway"/>, which rebuilds a
    /// platform receipt's lines from it to credit them. The platform's lookup returns a receipt's header,
    /// not its lines, so the two must derive them identically.
    /// </remarks>
    public static InvoiceDto BuildInvoice(
        DesktopSaleEntity sale, IEnumerable<DesktopSaleLineEntity> lines, TaxSettings tax)
    {
        // DocNum/DocEntry are deliberately left unset. The sale has no SAP document yet, and the
        // local primary key is not a SAP identifier: passing it as a DocEntry would make the
        // platform look up — and fiscalise — whichever unrelated SAP invoice holds that number.
        return new InvoiceDto
        {
            DocDate = sale.DocDate.ToString("yyyy-MM-dd"),
            CardCode = sale.CardCode,
            CardName = sale.CardName,
            DocTotal = sale.TotalAmount,
            VatSum = sale.VatAmount,
            DocCurrency = sale.Currency,
            Comments = sale.Comments,
            // In the order the lines were taken: HH is the position in this list, and a credit
            // finds its sale line by it. See DesktopSaleLineOrder.
            Lines = DesktopSaleLineOrder.Receipt(lines).Select(l =>
            {
                // The receipt is submitted TaxInclusive, and the platform reads GrossPrice in
                // preference to UnitPrice. A sale's UnitPrice is net and carries a separate
                // discount, so sending it raw declared a price that was neither discounted nor
                // taxed: the customer's VAT was understated on every receipt, and a discounted
                // line was declared at its undiscounted price.
                var effectivePrice = l.UnitPrice * (1 - l.DiscountPercent / 100m);
                var rate = tax.RateFor(l.TaxCode);
                var grossUnitPrice = effectivePrice * (1 + rate);

                return new InvoiceLineDto
                {
                    LineNum = l.LineNum,
                    ItemCode = l.ItemCode,
                    ItemDescription = l.ItemDescription,
                    Quantity = l.Quantity,
                    UnitPrice = l.UnitPrice,
                    GrossPrice = Math.Round(grossUnitPrice, 2, MidpointRounding.AwayFromZero),
                    // What the customer paid per unit, before it is rounded to cents: thirty units
                    // at 0.63525 are 19.06, and at 0.64 they are 19.20. Both REVMax and the platform
                    // file this one; GrossPrice is the same price rounded to the cent.
                    PriceAfterVat = Math.Round(grossUnitPrice, 6, MidpointRounding.AwayFromZero),
                    GrossTotal = Math.Round(l.Quantity * grossUnitPrice, 2, MidpointRounding.AwayFromZero),
                    LineTotal = l.LineTotal,
                    WarehouseCode = l.WarehouseCode,
                    // Without this every line fell through to the standard-rated default tax id,
                    // so a zero-rated item was declared to ZIMRA as standard-rated.
                    TaxCode = l.TaxCode,
                    DiscountPercent = l.DiscountPercent
                };
            }).ToList()
        };
    }

    /// <summary>The width of <see cref="DesktopSaleEntity.FiscalError"/>.</summary>
    internal const int MaxFiscalErrorLength = 2000;

    /// <summary>
    /// The device's refusal cut to the column, so a long one cannot fail the save that records the sale as
    /// refused, which would leave it Pending with nothing saying why.
    /// </summary>
    internal static string? FitFiscalError(string? error) =>
        error is null ? null : NotificationService.FitTo(error, MaxFiscalErrorLength);

    /// <summary>
    /// A till sale that did not fiscalise needs someone to act on it, and would otherwise exist only
    /// in the log and in the row's FiscalError.
    /// </summary>
    /// <remarks>
    /// Only the failures are notified. The sales themselves are far too frequent for the bell — they
    /// already reach the Web as a live "DesktopSaleCreated" hub event, which is the right shape for a
    /// feed.
    /// </remarks>
    private async Task NotifyFailedAsync(DesktopSaleEntity sale, CancellationToken cancellationToken)
    {
        try
        {
            // Whether the sweep takes a flagged sale again depends on the provider, which this does not
            // know, so it says what is true either way.
            var reconciliationNote = sale.FiscalizationRequiresReconciliation
                ? " The device did not say whether it signed this receipt, so nothing will send it again "
                    + "without first asking the device what it holds."
                : string.Empty;

            await notificationService.CreateNotificationAsync(
                ModuleNotificationFactory.CreateBroadcastNotification(
                    $"Sale Not Fiscalized: {sale.ExternalReferenceId}",
                    $"Sale {sale.ExternalReferenceId} for " +
                    $"{ModuleNotificationFactory.DescribeBusinessPartner(sale.CardCode, sale.CardName)} " +
                    $"totaling {ModuleNotificationFactory.DescribeMoney(sale.Currency, sale.TotalAmount)} " +
                    $"could not be fiscalized: {sale.FiscalError ?? "no detail was returned"}.{reconciliationNote}",
                    "Error",
                    "SalesOrder",
                    "DesktopSale",
                    sale.Id.ToString(),
                    "/desktop-sales",
                    new Dictionary<string, string>
                    {
                        ["saleId"] = sale.Id.ToString(),
                        ["externalReferenceId"] = sale.ExternalReferenceId ?? string.Empty,
                        ["cardCode"] = sale.CardCode ?? string.Empty,
                        ["cardName"] = sale.CardName ?? string.Empty,
                        ["currency"] = sale.Currency ?? string.Empty,
                        ["totalAmount"] = sale.TotalAmount.ToString(CultureInfo.InvariantCulture),
                        ["fiscalError"] = sale.FiscalError ?? string.Empty,
                        ["requiresReconciliation"] = sale.FiscalizationRequiresReconciliation
                            ? bool.TrueString
                            : bool.FalseString
                    }),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Failed to publish fiscalization failure notification for desktop sale {SaleId}", sale.Id);
        }
    }
}
