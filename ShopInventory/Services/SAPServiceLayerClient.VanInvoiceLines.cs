using ShopInventory.Common.Sap;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// One customer's invoice lines over a DocEntry range, read from INV1 by a stored query.
/// </summary>
/// <remarks>
/// <para>
/// Asking for <c>DocumentLines</c> on an invoice list costs the Service Layer about 65 ms an invoice, because
/// it builds each document whole. On 2026-12-22 a fortnight of one van, 264 invoices, took 17.5 s; the same
/// day 1,600 invoices without lines took about one.
/// </para>
/// <para>
/// One table and no join, for the reason <see cref="InvoiceLineCostSql"/> gives, so the customer is matched on
/// the row's own <c>BaseCard</c>. Amounts come back as text; see <see cref="SapSqlAmount"/>.
/// </para>
/// </remarks>
public partial class SAPServiceLayerClient
{
    internal const string VanInvoiceLinesQueryCode = "VAN_INV_LINES";

    /// <remarks>
    /// <c>PriceBefDi</c> is the Service Layer's <c>UnitPrice</c> and <c>TotalFrgn</c> its <c>RowTotalFC</c>.
    /// No values in the text and no trailing whitespace, so SAP keeps one object for every van.
    /// </remarks>
    internal static readonly string VanInvoiceLinesSql = $"""
SELECT
    T0."DocEntry",
    T0."LineNum",
    T0."ItemCode",
    T0."Dscription",
    {SapSqlAmount.Column("T0", "Quantity")},
    {SapSqlAmount.Column("T0", "PriceBefDi")},
    {SapSqlAmount.Column("T0", "Price")},
    {SapSqlAmount.Column("T0", "LineTotal")},
    {SapSqlAmount.Column("T0", "TotalFrgn")}
FROM INV1 T0
WHERE T0."DocEntry" >= :docEntryStart AND T0."DocEntry" <= :docEntryEnd
  AND T0."BaseCard" = :cardCode
ORDER BY T0."DocEntry", T0."LineNum"
""";

    public async Task<Dictionary<int, List<InvoiceLine>>> GetVanInvoiceLinesAsync(
        string cardCode,
        int docEntryStart,
        int docEntryEnd,
        CancellationToken cancellationToken = default)
    {
        var parameters = BuildDocEntryRangeParameters(docEntryStart, docEntryEnd);
        parameters["cardCode"] = cardCode;

        var rows = await ExecuteParameterisedSqlQueryAsync(
            VanInvoiceLinesQueryCode,
            "Van invoice lines",
            VanInvoiceLinesSql,
            parameters,
            cancellationToken);

        return rows
            .GroupBy(row => SapSqlRow.GetInt32(row, "DocEntry"))
            .ToDictionary(invoice => invoice.Key, invoice => invoice.Select(ReadVanInvoiceLine).ToList());
    }

    private static InvoiceLine ReadVanInvoiceLine(IReadOnlyDictionary<string, object?> row) => new()
    {
        LineNum = SapSqlRow.GetInt32(row, "LineNum"),
        ItemCode = SapSqlRow.GetString(row, "ItemCode"),
        ItemDescription = SapSqlRow.GetString(row, "Dscription"),
        Quantity = SapSqlAmount.Read(row, "Quantity"),
        UnitPrice = SapSqlAmount.Read(row, "PriceBefDi"),
        Price = SapSqlAmount.Read(row, "Price"),
        LineTotal = SapSqlAmount.Read(row, "LineTotal"),
        RowTotalFC = SapSqlAmount.Read(row, "TotalFrgn")
    };
}
