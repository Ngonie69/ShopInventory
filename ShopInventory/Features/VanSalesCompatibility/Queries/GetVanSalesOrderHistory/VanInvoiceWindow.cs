using ShopInventory.Models;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;

/// <summary>
/// A van's invoices for one window, as <see cref="VanInvoiceHistoryCache"/> answered it.
/// </summary>
/// <param name="Invoices">The window's invoices, newest first, at most the ceiling asked for.</param>
/// <param name="ReadInFull">
/// True when SAP was asked for the whole window; false when only the invoices added since the last
/// read were asked for and the rest came from memory.
/// </param>
/// <param name="AddedSinceLastRead">How many invoices the top-up brought in. Zero on a full read.</param>
/// <param name="HitCeiling">
/// True when the window holds more invoices than the ceiling, so the oldest are not listed.
/// </param>
/// <param name="ReadWholeBehind">
/// True when the held window's full read had passed the hour, so it is being read whole again in the
/// background for the calls after this one. Always false on a full read.
/// </param>
public sealed record VanInvoiceWindow(
    IReadOnlyList<Invoice> Invoices,
    bool ReadInFull,
    int AddedSinceLastRead,
    bool HitCeiling,
    bool ReadWholeBehind = false);
