namespace ShopInventory.Configuration;

/// <summary>
/// What a till may send on a sale. Section <c>DesktopSales</c>.
/// </summary>
public class DesktopSalesSettings
{
    public const string SectionName = "DesktopSales";

    /// <summary>
    /// Whether a shop till sale may be paid with several tenders (<c>payments</c> on
    /// <c>POST api/DesktopIntegration/sales</c>). Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A switch rather than a release, because three systems have to be ready in order: the
    /// Fiscalisation platform must declare a receipt's <c>payments</c> to ZIMRA before a split sale is
    /// signed, this API must store, settle and report them, and only then may a till offer the choice.
    /// Deploy the Fiscalisation update, then this API, then turn this on.
    /// </para>
    /// <para>
    /// Off, a sale that sends <c>payments</c> is refused with a message the till shows, and nothing is
    /// sold. Turning it off again later stops new split sales only; those already taken stay split.
    /// Tills read it from <c>GET api/DesktopIntegration/sales/payment-options</c>.
    /// </para>
    /// </remarks>
    public bool SplitPaymentsEnabled { get; set; }
}
