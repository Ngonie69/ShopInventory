using System.Globalization;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Common;

/// <summary>
/// Money as the customer portal states it: every amount in its own currency, and one total per currency.
/// </summary>
/// <remarks>
/// A customer can hold a USD account and a ZiG one, and one figure added across the two would be neither.
/// No currency reads as dollars, which is what SAP states an amount in when nothing says otherwise. So does
/// <c>##</c>, SAP's mark on an account that trades in several.
/// </remarks>
public static class PortalMoney
{
    /// <summary>"$1,234.50", or "ZiG 1,234.50" for any other currency.</summary>
    public static string Format(decimal amount, string? currency)
    {
        var number = amount.ToString("N2", CultureInfo.InvariantCulture);
        return IsUsd(currency) ? "$" + number : $"{SaleCurrency.Label(currency)} {number}";
    }

    /// <summary>Totals within a sentence, "$1,234.50 and ZiG 500.00", no line ending between a code and its number.</summary>
    public static string InWords(IEnumerable<(string Currency, decimal Total)> totals) =>
        string.Join(" and ", totals.Select(total => Format(total.Total, total.Currency).Replace(' ', '\u00A0')));

    /// <summary>What a currency is called where it stands alone.</summary>
    public static string Name(string? currency) => IsUsd(currency) ? "US dollars" : SaleCurrency.Label(currency);

    public static bool IsUsd(string? currency) => Key(currency) == SaleCurrency.Usd;

    /// <summary>The currency totals are kept under, both spellings of ZiG as one.</summary>
    public static string Key(string? currency) =>
        SaleCurrency.Key(currency, SaleCurrency.Usd) is var key and not "##" ? key : SaleCurrency.Usd;

    /// <summary>One total per currency the invoices are in, dollars first.</summary>
    public static List<(string Currency, decimal Total)> Totals(
        IEnumerable<CustomerInvoiceSummary> invoices, Func<CustomerInvoiceSummary, decimal> amount) =>
        SaleCurrency.Totals(invoices, invoice => Key(invoice.AmountsCurrency), invoice => amount(invoice));

    /// <summary>One total per currency the payments were made in, dollars first.</summary>
    public static List<(string Currency, decimal Total)> Totals(IEnumerable<CustomerPaymentSummary> payments) =>
        SaleCurrency.Totals(payments, payment => Key(payment.Currency), payment => payment.DocTotal);
}
