using ShopInventory.Web.Models;

namespace ShopInventory.Web.Common;

/// <summary>An incoming payment's money, each amount with the currency it is really in.</summary>
/// <remarks>
/// SAP keeps no total on a payment, only its means: cash, transfer, cheques and cards. The API adds them up as
/// <see cref="IncomingPaymentDto.DocTotal"/>, and on a payment that is not in US dollars also sends the total in the
/// payment's own currency. The two differ only when SAP stated the means in dollars. Nothing here converts.
/// </remarks>
public static class PaymentMoney
{
    /// <summary>The payment's own currency as totals are keyed; dollars when it carries none.</summary>
    public static string Currency(IncomingPaymentDto payment) => PortalMoney.Key(payment.DocCurrency);

    /// <summary>What the payment came to in its own currency.</summary>
    public static decimal Total(IncomingPaymentDto payment) => payment.DocTotalInDocumentCurrency ?? payment.DocTotal;

    /// <summary>The payment's total, "ZiG 30,500.00".</summary>
    public static string TotalText(IncomingPaymentDto payment) => SaleCurrency.Money(Total(payment), Currency(payment));

    /// <summary>One of the payment's means, its cash or its transfer, in the currency SAP stated it in.</summary>
    public static string MeansText(IncomingPaymentDto payment, decimal amount) =>
        SaleCurrency.Money(amount, Total(payment) == payment.DocTotal ? Currency(payment) : SaleCurrency.Usd);

    /// <summary>
    /// What the payment put towards one invoice: in the payment's own currency when SAP gave that, and otherwise
    /// in dollars, which is what <see cref="PaymentInvoiceDto.SumApplied"/> always is.
    /// </summary>
    public static string AppliedText(IncomingPaymentDto payment, PaymentInvoiceDto invoice) =>
        Currency(payment) != SaleCurrency.Usd && invoice.SumAppliedFC != 0
            ? SaleCurrency.Money(invoice.SumAppliedFC, Currency(payment))
            : SaleCurrency.Money(invoice.SumApplied, SaleCurrency.Usd);

    /// <summary>One total per currency the payments were made in, dollars first.</summary>
    public static List<(string Currency, decimal Total)> Totals(IEnumerable<IncomingPaymentDto> payments) =>
        SaleCurrency.Totals(payments, Currency, payment => Total(payment));
}
