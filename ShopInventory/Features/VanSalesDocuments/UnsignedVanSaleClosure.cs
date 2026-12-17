using ShopInventory.Common.Sales;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.VanSalesDocuments;

/// <summary>
/// Which online van sales a person may close as not a sale, and what a closed one is.
/// </summary>
/// <remarks>
/// <para><b>Why closing exists.</b> An online van sale writes its row before the device is asked, so a sale
/// the device never signed is left behind as a row with no receipt and no invoice. Any later resend of its
/// van order signs it, which is right when the customer has the goods and wrong when they do not: the rep
/// sold the same basket again under another van order (INV48190 and INV48202 on 2026-12-16), or it never left
/// the van. Closing records that it was not a sale, and from then on nothing signs it.</para>
///
/// <para><b>One rule, three readers.</b> The close command refuses from it, the invoice detail offers its
/// button on it, and the poster and the lists read <see cref="IsClosed(DateTime?, DesktopSaleFiscalizationStatus)"/>. Written apart, a button would be
/// offered that the command refuses, or a list would show a sale the poster will never sign.</para>
///
/// <para><b>A receipt always wins.</b> A sale that signed is a sale, whatever else is recorded on its row,
/// so <see cref="IsClosed(DateTime?, DesktopSaleFiscalizationStatus)"/> is false for one that has signed. That covers a resend that was already at the
/// device in the instant it was closed.</para>
/// </remarks>
public static class UnsignedVanSaleClosure
{
    internal const int MinReasonLength = 5;
    internal const int MaxReasonLength = 500;

    /// <summary>Whether this row is a closed sale: closed, and never signed.</summary>
    public static bool IsClosed(DateTime? closedAtUtc, DesktopSaleFiscalizationStatus status) =>
        closedAtUtc is not null && status != DesktopSaleFiscalizationStatus.Success;

    public static bool IsClosed(DesktopSaleEntity sale) =>
        IsClosed(sale.ClosedAsNotSaleAtUtc, sale.FiscalizationStatus);

    /// <summary>Why this sale may not be closed as not a sale, or null when it may.</summary>
    /// <param name="sourceSystem">The row's source; only an online van sale's row is closed here.</param>
    /// <param name="status">Its fiscalisation status.</param>
    /// <param name="requiresReconciliation">The device could not say whether it signed.</param>
    /// <param name="receiptNumber">The receipt number on the row or its queue entry, if any.</param>
    /// <param name="sapDocNum">The invoice it posted as, from the row, reservation or queue entry.</param>
    /// <param name="closedAtUtc">When it was closed, if it was.</param>
    /// <param name="reservationStatus">The status of the reservation holding its stock, if it has one.</param>
    /// <param name="queueStatus">Its invoice queue entry's status, if it has one.</param>
    public static string? Refusal(
        string? sourceSystem,
        DesktopSaleFiscalizationStatus status,
        bool requiresReconciliation,
        string? receiptNumber,
        int? sapDocNum,
        DateTime? closedAtUtc,
        string? reservationStatus,
        InvoiceQueueStatus? queueStatus)
    {
        if (!string.Equals(sourceSystem, SaleSourceSystems.VanSalesOnline, StringComparison.Ordinal))
        {
            return "Only an online van sale that never signed can be closed as not a sale.";
        }

        if (status == DesktopSaleFiscalizationStatus.Success || !string.IsNullOrWhiteSpace(receiptNumber))
        {
            return "This sale has a fiscal receipt, so it is a sale. Raise a credit note to reverse it.";
        }

        if (closedAtUtc is not null)
        {
            return "This sale is already closed as not a sale.";
        }

        if (requiresReconciliation)
        {
            return "The fiscal device may have signed this sale. Check it on the fiscalisation console first: "
                   + "if ZIMRA has no receipt for it, Retry submission signs it once.";
        }

        if (sapDocNum is not null)
        {
            return "This sale is already in SAP.";
        }

        if (reservationStatus is ReservationStatus.Confirmed or ReservationStatus.Confirming)
        {
            return "This sale is being posted to SAP.";
        }

        if (queueStatus is not null and not InvoiceQueueStatus.Cancelled)
        {
            return $"Its invoice queue entry is {queueStatus}, and the queue may still sign it.";
        }

        // Written Pending just before the device is called: while its stock is still held, the request that
        // wrote it may be waiting on the device this second.
        if (status == DesktopSaleFiscalizationStatus.Pending
            && string.Equals(reservationStatus, ReservationStatus.Pending, StringComparison.Ordinal))
        {
            return "This sale may still be signing: its stock is still held. Close it once the hold lapses.";
        }

        return null;
    }
}
