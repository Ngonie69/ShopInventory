using System.Globalization;

namespace ShopInventory.Web.Common;

/// <summary>
/// The currency a sale's money is read in, for pages that total sales by currency.
/// </summary>
/// <remarks>
/// From 2026-12-21 the shop tills sell in ZiG as well as USD, and a till writes the currency as it
/// was sent: "ZWG" or "ZiG". Both are one currency, keyed <see cref="Zig"/> here as the API's
/// <c>ManagementSalesRollup.CurrencyKey</c> keys it, so a day's ZiG takings are one total, not two.
/// ZWL, the old Zimbabwe dollar, is a different currency and stays apart.
/// <para>
/// Dollars always read first: the tills price in them, and a ZiG total is twenty-odd times the
/// dollar one, so sorting by amount would push the dollar figure off any list that shows only the
/// largest.
/// </para>
/// </remarks>
public static class SaleCurrency
{
    /// <summary>The key both ZiG spellings are read under.</summary>
    public const string Zig = "ZIG";

    /// <summary>The key US dollars are read under.</summary>
    public const string Usd = "USD";

    /// <summary>
    /// The currency's key: trimmed and upper-cased, with "ZWG" and "ZiG" read as one; <paramref name="blank"/>
    /// when the sale carried none.
    /// </summary>
    public static string Key(string? currency, string blank = "—")
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            return blank;
        }

        var key = currency.Trim().ToUpperInvariant();
        return key is "ZWG" or Zig ? Zig : key;
    }

    /// <summary>How a currency is written to a reader: "ZiG" for either ZiG spelling, anything else as given.</summary>
    public static string Label(string? currency) =>
        Key(currency, string.Empty) == Zig ? "ZiG" : currency?.Trim() ?? string.Empty;

    /// <summary>Currencies in reading order: dollars first, then by key.</summary>
    public static IEnumerable<T> InReadingOrder<T>(IEnumerable<T> items, Func<T, string> currency) =>
        items.OrderBy(item => currency(item) == Usd ? 0 : 1).ThenBy(currency, StringComparer.Ordinal);

    /// <summary>
    /// Amounts summed per currency, both ZiG spellings into one, in reading order. Items with no amount are
    /// left out; items with no currency are totalled under <paramref name="blank"/>.
    /// </summary>
    public static List<(string Currency, decimal Total)> Totals<T>(
        IEnumerable<T> items, Func<T, string?> currency, Func<T, decimal?> amount, string blank = "—") =>
        InReadingOrder(
                items
                    .Where(item => amount(item) is not null)
                    .GroupBy(item => Key(currency(item), blank))
                    .Select(g => (Currency: g.Key, Total: g.Sum(item => amount(item)!.Value))),
                t => t.Currency)
            .ToList();

    /// <summary>
    /// "USD 1,200.00", or "ZiG 30,500.00" for either ZiG spelling; the amount alone when there is no currency.
    /// </summary>
    public static string Money(decimal amount, string? currency)
    {
        var text = amount.ToString("N2", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(currency) ? text : $"{Label(currency)} {text}";
    }

    /// <summary>
    /// Each currency's total, in reading order: "USD 1,200.00 · ZiG 30,500.00". The bare amount 0.00 when
    /// there is nothing to total.
    /// </summary>
    public static string MoneyByCurrency(IEnumerable<(string Currency, decimal Total)> totals)
    {
        var parts = totals.Select(t => Money(t.Total, t.Currency)).ToList();
        return parts.Count == 0 ? 0m.ToString("N2", CultureInfo.InvariantCulture) : string.Join(" · ", parts);
    }
}
