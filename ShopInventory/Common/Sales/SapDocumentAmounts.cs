using ShopInventory.Models;

namespace ShopInventory.Common.Sales;

/// <summary>
/// A SAP marketing document's amounts in the document's own currency: sales orders, quotations,
/// purchase orders, purchase invoices, goods receipt POs and purchase quotations.
/// </summary>
/// <remarks>
/// SAP keeps two sets of figures on every document. <c>DocTotal</c>, <c>VatSum</c>,
/// <c>TotalDiscount</c> and each line's <c>LineTotal</c> are in the company's local currency (USD).
/// The same figures in the document's own currency are <c>DocTotalFc</c>, <c>VatSumFc</c>,
/// <c>TotalDiscountFC</c> and <c>RowTotalFC</c>, and SAP fills them only when that currency is a
/// foreign one; on a USD document they are zero.
///
/// <para>
/// Reading the local set for a ZiG order shows its USD value under a ZiG label: SO-20261102-0063
/// (TMP191, SAP 86228) is ZiG 229,172.44 in SAP and read back as "ZiG 7,639.08", its value
/// divided by the rate of 30.
/// </para>
/// </remarks>
public static class SapDocumentAmounts
{
    /// <summary>Whether SAP holds the document in a currency other than the company's local one.</summary>
    public static bool IsForeignCurrency(ISapDocumentAmounts document) =>
        document.DocTotalFc is { } foreignTotal && foreignTotal != 0m;

    /// <summary>The document total, tax included, in the document's currency. Null when SAP sent no total.</summary>
    public static decimal? DocTotal(ISapDocumentAmounts document) =>
        IsForeignCurrency(document) ? document.DocTotalFc : document.DocTotal;

    /// <summary>
    /// The document total in <paramref name="documentCurrency"/>, the currency the document names. Null when that
    /// is a foreign one and SAP sent no total in it.
    /// </summary>
    /// <remarks>
    /// <see cref="DocTotal"/> gives the US dollar figure for such a document, which a caller comparing it with the
    /// document's own prices, or printing it beside the document's currency, cannot tell from the right one.
    /// </remarks>
    public static decimal? DocTotalIn(string? documentCurrency, ISapDocumentAmounts document)
    {
        if (CurrencyTaxCodes.IsUsd(documentCurrency))
            return document.DocTotal;

        if (IsForeignCurrency(document))
            return document.DocTotalFc;

        // SAP's foreign total is zero on a document that came to nothing, too, and nothing is the same in both.
        return document.DocTotal == 0m ? 0m : null;
    }

    /// <summary>
    /// The document total to show a person, with the currency it is really in: the document's own, or US dollars
    /// when SAP sent no other total.
    /// </summary>
    public static (string? Currency, decimal Total) TotalToShow(string? documentCurrency, ISapDocumentAmounts document) =>
        DocTotalIn(documentCurrency, document) is { } total
            ? (documentCurrency, total)
            : ("USD", document.DocTotal.GetValueOrDefault());

    /// <summary>
    /// Whether a unit price on a foreign-currency document is in the document's currency, rather than in dollars.
    /// </summary>
    /// <remarks>
    /// Unlike its totals, SAP has one figure per price and keeps it in the currency the line was priced in, which
    /// is the document's unless somebody priced the line otherwise. The line's own totals say which: times the
    /// quantity, a price comes near the foreign total or near the dollar one. ZiG order 86228 is the first kind —
    /// 30 at 133.80, a <c>RowTotalFC</c> of 4,014.00 against a <c>LineTotal</c> of 133.80.
    /// </remarks>
    /// <param name="extendedPrice">The price times the line's quantity, less any discount the totals are after.</param>
    /// <param name="foreignTotal">The line's total in the document's currency.</param>
    /// <param name="localTotal">The same total in US dollars.</param>
    public static bool IsPriceInDocumentCurrency(decimal extendedPrice, decimal foreignTotal, decimal localTotal) =>
        Math.Abs(extendedPrice - foreignTotal) <= Math.Abs(extendedPrice - localTotal);

    /// <summary>The document's tax in its own currency. Null when SAP sent none.</summary>
    public static decimal? VatSum(ISapDocumentAmounts document) =>
        IsForeignCurrency(document)
            ? document.VatSumFc ?? ToDocumentCurrency(document, document.VatSum)
            : document.VatSum;

    /// <summary>The header discount in the document's own currency. Null when SAP sent none.</summary>
    public static decimal? TotalDiscount(ISapDocumentAmounts document) =>
        IsForeignCurrency(document)
            ? document.TotalDiscountFC ?? ToDocumentCurrency(document, document.TotalDiscount)
            : document.TotalDiscount;

    /// <summary>A line's total in the document's currency. Null when SAP sent none.</summary>
    public static decimal? LineTotal(ISapDocumentAmounts document, ISapDocumentLineAmounts line) =>
        IsForeignCurrency(document)
            ? line.RowTotalFC ?? ToDocumentCurrency(document, line.LineTotal)
            : line.LineTotal;

    /// <summary>
    /// Converts a local-currency amount at the document's own ratio of its two totals, for a read
    /// that left the foreign-currency field out of its <c>$select</c>. A local-currency document's
    /// amount comes back as it went in.
    /// </summary>
    public static decimal? ToDocumentCurrency(ISapDocumentAmounts document, decimal? localAmount)
    {
        if (localAmount is not { } amount)
            return null;

        if (!IsForeignCurrency(document))
            return amount;

        if (document.DocTotal is not { } localTotal || localTotal == 0m)
            return document.DocRate is { } rate && rate > 0m ? Math.Round(amount * rate, 2) : null;

        return Math.Round(amount * document.DocTotalFc.GetValueOrDefault() / localTotal, 2);
    }
}
