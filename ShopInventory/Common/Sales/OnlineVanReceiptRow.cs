using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Sales;

/// <summary>
/// Keeps an online van sale's receipt row in step with the queue entry that signed it.
/// </summary>
/// <remarks>
/// <para>
/// An online van sale keeps its receipt on a <see cref="DesktopSaleEntity"/> under
/// <see cref="SaleSourceSystems.VanSalesOnline"/>. When the device cannot say whether it signed, the sale is
/// handed to the invoice queue as <see cref="InvoiceQueueStatus.RequiresReview"/>, and a person's Retry has
/// <c>InvoicePostingJob</c> sign it, or adopt the receipt the device already holds. The job writes that
/// receipt onto the queue entry. Until this existed nothing copied it to the row, which went on saying the
/// fiscal outcome was unresolved: on 17 December 2026 INV48178 was signed as receipt 32007 and invoiced in
/// SAP as #838338, and its drawer still said ZIMRA had not answered. Desktop Sales, the fiscalisation work
/// queue and the management report read the row too, so they still counted the sale as unsigned.
/// </para>
/// <para>
/// The fields are the ones <c>DesktopSaleFiscaliser</c> writes when it signs a sale itself. A row that is
/// already signed is left alone: its receipt is the one its handset was given.
/// </para>
/// </remarks>
public static class OnlineVanReceiptRow
{
    /// <summary>
    /// Copies the receipt on <paramref name="entry"/> onto <paramref name="row"/>, when the entry has one and
    /// the row does not.
    /// </summary>
    /// <returns>True when the row was changed.</returns>
    public static bool AdoptQueueReceipt(DesktopSaleEntity row, InvoiceQueueEntity entry, DateTime nowUtc)
    {
        if (!string.Equals(row.SourceSystem, SaleSourceSystems.VanSalesOnline, StringComparison.Ordinal)
            || row.FiscalizationStatus == DesktopSaleFiscalizationStatus.Success
            || string.IsNullOrWhiteSpace(entry.FiscalReceiptNumber))
        {
            return false;
        }

        row.FiscalizationStatus = DesktopSaleFiscalizationStatus.Success;
        row.FiscalisedAtUtc = nowUtc;
        row.FiscalizationRequiresReconciliation = false;
        row.FiscalError = null;
        row.FiscalReceiptNumber = entry.FiscalReceiptNumber;
        // The entry may not carry every part of the receipt; a value already on the row is never blanked by
        // one that is absent, as when the fiscaliser adopts a receipt the device already held.
        row.FiscalDeviceNumber = entry.FiscalDeviceNumber ?? row.FiscalDeviceNumber;
        row.FiscalQRCode = entry.FiscalQrCode ?? row.FiscalQRCode;
        row.FiscalVerificationCode = entry.FiscalVerificationCode ?? row.FiscalVerificationCode;
        row.FiscalDayNo = entry.FiscalDayNo ?? row.FiscalDayNo;
        return true;
    }
}
