using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Fiscalization;

/// <summary>
/// Puts a receipt the invoice queue signed onto the online van sale's own row.
/// </summary>
/// <remarks>
/// <para>An online van sale is normally signed by the fiscal-first poster, which writes the receipt to the
/// sale row and only then queues the invoice. When that signing ended without an answer, or never ran, the
/// queue is what signs it: Retry on the Exception Center or in the van invoice drawer puts the entry back,
/// and the posting job signs it from the entry's payload. That receipt went onto the queue entry only.</para>
///
/// <para>Then the row went on saying Failed and "needs reconciliation" for a sale ZIMRA holds a receipt for.
/// That is what the fiscalisation console, Desktop Sales and the handset's sale lookup all read, so the sale
/// sat on the console for good and the rep was told it never signed. INV48178 on 2026-12-17: receipt 32007
/// and SAP invoice 838338, its row still Failed.</para>
///
/// <para>A value already on the row is never blanked by one the queue lacks, as when the fiscaliser
/// recovers a receipt from the platform.</para>
/// </remarks>
public static class QueuedReceiptOnSale
{
    /// <summary>
    /// Copies the receipt onto <paramref name="sale"/> unless the row already records a receipt.
    /// True when the row changed.
    /// </summary>
    public static bool Adopt(
        DesktopSaleEntity sale,
        string? receiptNumber,
        string? deviceSerial,
        string? qrCode,
        string? verificationCode,
        string? fiscalDayNo,
        DateTime fiscalisedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(receiptNumber)
            || sale.FiscalizationStatus == DesktopSaleFiscalizationStatus.Success)
        {
            return false;
        }

        sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Success;
        sale.FiscalisedAtUtc ??= fiscalisedAtUtc;
        sale.FiscalizationRequiresReconciliation = false;
        sale.FiscalReceiptNumber = receiptNumber;
        sale.FiscalDeviceNumber = deviceSerial ?? sale.FiscalDeviceNumber;
        sale.FiscalQRCode = qrCode ?? sale.FiscalQRCode;
        sale.FiscalVerificationCode = verificationCode ?? sale.FiscalVerificationCode;
        sale.FiscalDayNo = fiscalDayNo ?? sale.FiscalDayNo;
        sale.FiscalError = null;
        return true;
    }

    /// <summary>The queue entry's receipt onto the sale row: see <see cref="Adopt(DesktopSaleEntity, string?, string?, string?, string?, string?, DateTime)"/>.</summary>
    public static bool Adopt(DesktopSaleEntity sale, InvoiceQueueEntity entry, DateTime fiscalisedAtUtc) =>
        Adopt(
            sale,
            entry.FiscalReceiptNumber,
            entry.FiscalDeviceNumber,
            entry.FiscalQrCode,
            entry.FiscalVerificationCode,
            entry.FiscalDayNo,
            fiscalisedAtUtc);
}
