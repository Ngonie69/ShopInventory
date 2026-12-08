using ShopInventory.Models;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;

/// <summary>
/// One read of a van's invoice window from SAP, newest first, with each invoice's lines.
/// </summary>
/// <param name="afterDocEntry">
/// Null for the whole window; otherwise only the invoices SAP added after this DocEntry.
/// </param>
/// <param name="top">The most invoices to return.</param>
/// <param name="cancellationToken">Cancels the read.</param>
public delegate Task<List<Invoice>> VanInvoiceWindowRead(
    int? afterDocEntry,
    int top,
    CancellationToken cancellationToken);
