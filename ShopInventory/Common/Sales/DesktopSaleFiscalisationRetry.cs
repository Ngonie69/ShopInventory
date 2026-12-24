using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Sales;

/// <summary>
/// Which unfiscalised sales may be offered to the fiscal device again, automatically or on request.
/// </summary>
/// <remarks>
/// <para>
/// One rule with three readers: <c>DesktopSaleFiscalisationSweep</c> selects on it, the retry command
/// refuses from it, and the sales list and fiscalisation console describe it. Written separately, those
/// drift, and the direction they drift in is a console that says "retried automatically" about a sale
/// nothing will ever touch again. That is how a shop-till sale that failed at the counter came to sit
/// "Fiscal Failed" indefinitely.
/// </para>
/// <para>
/// <b>Every retry asks the device first.</b> A retry is only safe because the sale's fiscal invoice number
/// is its external reference, stable across attempts, and the device is asked whether it already holds a
/// receipt under that number before anything is submitted. If it cannot be asked, nothing is sent.
/// </para>
/// </remarks>
public static class DesktopSaleFiscalisationRetry
{
    /// <summary>
    /// How long a shop till's own request may still be fiscalising a sale it committed as Pending.
    /// </summary>
    /// <remarks>
    /// A till sale is saved Pending and then fiscalised inline, in the request, so a Pending till sale is
    /// normally a request still waiting on the device. Offering it again inside that window would put a
    /// second submission in flight beside the first. Well past any client timeout, a Pending till sale is
    /// a request that died — the process restarted, the save failed — and nothing else will finish it.
    /// </remarks>
    public static readonly TimeSpan InlineRequestWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The sources whose sales are fiscalised on this side and may therefore be retried here.
    /// </summary>
    /// <remarks>
    /// Van sales are never here. The handset signs for itself and its receipts are handed on by
    /// <c>VanSalesSignedReceiptIngestService</c>, so fiscalising one here would file a second receipt for a
    /// sale that already has one. <see cref="SaleSourceSystems.VanSalesOnline"/> rows carry a receipt for an
    /// invoice already fiscalised in the request that made it.
    /// </remarks>
    public static string[] RetriedSources() => [SaleSourceSystems.Vending, SaleSourceSystems.ShopTill];

    /// <summary>
    /// Whether an earlier attempt may already have reached the device, so it must be asked before sending.
    /// </summary>
    /// <remarks>
    /// A shop till sale always counts. Its inline attempt increments the counter in memory and a request
    /// that died before saving leaves zero on the row, so the counter cannot be trusted to say no. Nor can it
    /// for a sale refused by a blocked device, which is not charged an attempt.
    /// </remarks>
    public static bool MayAlreadyBeFiled(DesktopSaleEntity sale) =>
        sale.FiscalizationAttempts > 0 ||
        sale.FiscalizationRequiresReconciliation ||
        sale.FiscalizationBlockedAtUtc is not null ||
        string.Equals(sale.SourceSystem, SaleSourceSystems.ShopTill, StringComparison.Ordinal);


    /// <summary>
    /// Whether a shop till's own request may still be fiscalising this sale.
    /// </summary>
    public static bool IsInlineRequestInFlight(
        string? sourceSystem,
        DesktopSaleFiscalizationStatus status,
        DateTime createdAtUtc,
        DateTime nowUtc) =>
        status == DesktopSaleFiscalizationStatus.Pending &&
        string.Equals(sourceSystem, SaleSourceSystems.ShopTill, StringComparison.Ordinal) &&
        createdAtUtc > nowUtc - InlineRequestWindow;

    /// <summary>
    /// Why this sale may not be fiscalised again on request, or null when it may.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The attempt budget and the lookback window are not part of this. They ration the automatic
    /// retries; a person pressing Retry has overruled them, usually having just fixed what the device was
    /// refusing.
    /// </para>
    /// <para>
    /// A sale marked for reconciliation may be retried on request, and the sweep asks about one again after a
    /// wait: an unresolved submission is held by the platform's own reservation for the invoice number, which
    /// refuses every resubmission (409 <c>IDEMPOTENCY_RECONCILIATION_REQUIRED</c>) until the platform or a
    /// person settles it. This used to be refused too, on the
    /// grounds that the platform's receipt check reads an archive that can miss a receipt FDMS holds. That
    /// much is true, but the platform does not rely on the archive: its
    /// reservation for the invoice number, taken across every device before FDMS is called, refuses a
    /// resubmission while an earlier one is unresolved. So the refusal here guarded nothing the platform
    /// did not, and it left the sale with no way forward once the reservation was resolved on the console.
    /// A retry before that is refused by the platform with a 409 and the sale stays marked.
    /// </para>
    /// </remarks>
    public static string? ManualRefusal(
        string? sourceSystem,
        DesktopSaleFiscalizationStatus status,
        DateTime createdAtUtc,
        DateTime nowUtc)
    {
        if (status == DesktopSaleFiscalizationStatus.Success)
        {
            return "This sale is already fiscalised.";
        }

        // Skipped is retryable, and used not to be — it was refused with "fiscalisation was not asked
        // for when this sale was made", which was true and was not a reason. It became a reason the
        // moment the posting services stopped admitting a Skipped sale to SAP: the sale then has no
        // receipt, no invoice and no way to acquire either, and refusing the one control that could
        // still fix it strands the money permanently.
        //
        // Safe for the same reason every retry here is safe — the device is asked whether it already
        // holds a receipt under this sale's reference before anything is submitted, and if it cannot
        // be asked, nothing is sent. Whether fiscalisation was originally asked for changes nothing
        // about that question.

        if (sourceSystem is null || !RetriedSources().Contains(sourceSystem))
        {
            return string.Equals(sourceSystem, SaleSourceSystems.VanSales, StringComparison.Ordinal)
                ? "This van sale is signed on its handset, not here."
                : string.Equals(sourceSystem, SaleSourceSystems.VanSalesOnline, StringComparison.Ordinal)
                    ? "An online van sale is signed when the handset sends it, not from here. If the device "
                      + "could not say whether it signed, put the sale's queue entry back with Retry in the "
                      + "Exception Center, which asks the device before signing."
                    : "This sale is not fiscalised by this system, so there is nothing to retry here.";
        }

        if (IsInlineRequestInFlight(sourceSystem, status, createdAtUtc, nowUtc))
        {
            return "The till is still fiscalising this sale. Give it a few minutes.";
        }

        return null;
    }
}
