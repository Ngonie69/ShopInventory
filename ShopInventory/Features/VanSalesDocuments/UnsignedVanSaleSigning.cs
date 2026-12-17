using ShopInventory.Common.Sales;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.VanSalesDocuments;

/// <summary>
/// Which online van sales an administrator may sign and post from the office, when the handset will not.
/// </summary>
/// <remarks>
/// <para><b>Why this exists.</b> An online van sale is signed when the handset sends it. On 2026-12-16 a refused
/// notification broke the save of INV48192 and INV48202 before anything was queued, so the handset was told
/// they were still fiscalising and nothing on the server could sign them: Post to SAP needs a receipt, Retry
/// fiscalisation leaves an online sale to its handset, and the queue's Retry needs a queue entry they never got.
/// The only way left was to ask the rep to resend, which depends on the phone still holding the basket.</para>
///
/// <para><b>What it does instead.</b> The handset's own resend, from the office: the sale goes through
/// <c>VanSaleFiscalFirstPoster</c> with its van order, so the device is asked for an existing receipt before
/// anything is signed, and the invoice posts from the sale's reservation. A lapsed hold is taken back only after
/// the van's stock is checked again.</para>
///
/// <para><b>One rule, two readers.</b> The command refuses from it and the invoice detail offers its button on
/// it, so a button shown is one the command takes.</para>
/// </remarks>
public static class UnsignedVanSaleSigning
{
    /// <summary>Why this sale may not be signed and posted from the office, or null when it may.</summary>
    /// <param name="sourceSystem">The row's source; only an online van sale's receipt row is signed here.</param>
    /// <param name="status">Its fiscalisation status.</param>
    /// <param name="requiresReconciliation">The device could not say whether it signed.</param>
    /// <param name="receiptNumber">The receipt number on the row or its queue entry, if any.</param>
    /// <param name="sapDocNum">The invoice it posted as, from the row, reservation or queue entry.</param>
    /// <param name="closedAtUtc">When it was closed as not a sale, if it was.</param>
    /// <param name="reservationStatus">The status of the reservation it posts from; null when it has none.</param>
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
            return "Only an online van sale that never signed is signed from here.";
        }

        if (closedAtUtc is not null)
        {
            return "This sale was closed as not a sale, so it is not signed.";
        }

        if (sapDocNum is not null)
        {
            return "This sale is already in SAP.";
        }

        if (status == DesktopSaleFiscalizationStatus.Success || !string.IsNullOrWhiteSpace(receiptNumber))
        {
            return "This sale is already fiscalised.";
        }

        // Its queue entry's Retry already asks the device before signing, and a second lever on the same sale
        // is two ways to send it at once.
        if (queueStatus is not null)
        {
            return queueStatus is InvoiceQueueStatus.Failed or InvoiceQueueStatus.RequiresReview
                ? "This sale has an invoice queue entry. Put it back with Retry submission, which asks the device "
                  + "before signing."
                : $"Its invoice queue entry is {queueStatus}, so the queue has it.";
        }

        if (requiresReconciliation)
        {
            return "The fiscal device may have signed this sale. Check it on the fiscalisation console first.";
        }

        if (reservationStatus is null)
        {
            return "This sale has no stock reservation to post from, so it cannot be signed from here.";
        }

        if (reservationStatus is ReservationStatus.Confirmed or ReservationStatus.Confirming)
        {
            return "This sale is being posted to SAP.";
        }

        if (string.Equals(reservationStatus, ReservationStatus.Cancelled, StringComparison.Ordinal))
        {
            return "This sale's stock reservation was cancelled, so it is not signed from here. Sell it again as a "
                   + "new sale if the customer is taking the goods.";
        }

        // Written Pending just before the device is called: while its stock is still held, the request that
        // wrote it may be waiting on the device this second, and asking again now could sign it twice.
        if (status == DesktopSaleFiscalizationStatus.Pending
            && string.Equals(reservationStatus, ReservationStatus.Pending, StringComparison.Ordinal))
        {
            return "This sale may still be signing: its stock is still held. Sign it once the hold lapses.";
        }

        return null;
    }
}
