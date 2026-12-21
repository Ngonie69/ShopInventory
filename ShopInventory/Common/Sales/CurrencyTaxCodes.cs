namespace ShopInventory.Common.Sales;

/// <summary>
/// The output VAT group a line is charged under in the currency of the document it is on.
/// </summary>
/// <remarks>
/// SAP's item master records one VAT group per item, and for most of the catalogue — butter, cheese,
/// cream, yoghurt, ice cream — that group is <c>O1</c>. SAP names <c>O1</c> "15.5% Output VAT ZWL": it is
/// the old Zimbabwe dollar's group, posting to tax account 805000, and right for no document this company
/// raises today. Each live currency has its own standard-rated group:
/// <list type="bullet">
/// <item><c>O01</c>, "15.5% Output VAT USD", tax account 805600, on a USD document.</item>
/// <item><c>O8</c>, "15.5% Output VAT ZiG", tax account 805650, on a ZiG document.</item>
/// </list>
/// The rate is 15.5% in all three, so a document on the wrong group is refused by nothing and no total
/// changes: the VAT simply lands in the wrong ledger. That is how the first ZiG till sale, invoice
/// 842436 on COR013 on 21 December 2026, posted its VAT under <c>O1</c> — this class used to call
/// <c>O1</c> the ZiG group and passed it through unchanged on ZiG documents.
///
/// <para>
/// Only the standard-rated groups are swapped. Exempt and zero-rated groups are the same in every
/// currency and pass through untouched, as does every code on a document in any other currency.
/// </para>
/// </remarks>
public static class CurrencyTaxCodes
{
    /// <summary>Standard-rated output VAT, ZiG ("15.5% Output VAT ZiG").</summary>
    public const string ZigStandard = "O8";

    /// <summary>Standard-rated output VAT, USD ("15.5% Output VAT USD").</summary>
    public const string UsdStandard = "O01";

    /// <summary>
    /// Standard-rated output VAT for the retired Zimbabwe dollar ("15.5% Output VAT ZWL"). Still on
    /// most of the item master, so it arrives on lines and is replaced by the document's own group.
    /// </summary>
    public const string ZwlStandard = "O1";

    /// <summary>
    /// Whether a document in this currency is a USD one. Blank counts: SAP posts a document that names
    /// no currency in the company's local currency, which is USD.
    /// </summary>
    public static bool IsUsd(string? currency)
        => string.IsNullOrWhiteSpace(currency)
           || string.Equals(currency.Trim(), "USD", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a document in this currency is a ZiG one, however the currency is spelled.</summary>
    public static bool IsZig(string? currency)
        => !string.IsNullOrWhiteSpace(currency)
           && string.Equals(SapCurrencyCodes.ToSapCode(currency), SapCurrencyCodes.Zig, StringComparison.Ordinal);

    /// <summary>
    /// The tax code to charge on a document in <paramref name="currency"/>: any standard-rated group
    /// (<c>O1</c>, <c>O01</c>, <c>O8</c>) becomes <c>O01</c> on a USD document and <c>O8</c> on a ZiG one.
    /// Every other code, and every code on a document in another currency, is returned unchanged.
    /// </summary>
    public static string? ForCurrency(string? taxCode, string? currency)
    {
        if (!IsStandard(taxCode))
            return taxCode;

        if (IsUsd(currency))
            return UsdStandard;

        return IsZig(currency) ? ZigStandard : taxCode;
    }

    /// <summary>Whether this code is one of the 15.5% standard-rated groups, in any currency.</summary>
    public static bool IsStandard(string? taxCode)
    {
        var code = taxCode?.Trim();
        return string.Equals(code, ZwlStandard, StringComparison.OrdinalIgnoreCase)
               || string.Equals(code, UsdStandard, StringComparison.OrdinalIgnoreCase)
               || string.Equals(code, ZigStandard, StringComparison.OrdinalIgnoreCase);
    }
}
