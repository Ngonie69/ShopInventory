using ShopInventory.Models;

namespace ShopInventory.Common.Sales;

/// <summary>An incoming payment's total in the payment's own currency.</summary>
/// <remarks>
/// SAP has no total on a payment, only its means: cash, transfer, cheques and cards. This system reads those as
/// being in the payment's own currency (<see cref="IncomingPayment.DocTotal"/>), but no ZiG payment has been
/// compared with SAP's own screen. So wherever SAP sends an amount in both currencies, that decides:
/// <list type="bullet">
/// <item><c>CashSumFC</c> beside a different <c>CashSum</c>: the means are in dollars.</item>
/// <item>What the payment settled, <c>AppliedFC</c> in its own currency and <c>SumApplied</c> in dollars: the
/// means are in whichever the total comes nearer.</item>
/// </list>
/// Means found to be in dollars are converted at the payment's own ratio of the two. With nothing to compare,
/// as on a payment on account, the total is taken as it is.
/// </remarks>
public static class SapPaymentAmounts
{
    /// <summary>Null for a US dollar payment, whose <see cref="IncomingPayment.DocTotal"/> is already that.</summary>
    public static decimal? TotalInDocumentCurrency(IncomingPayment payment)
    {
        if (CurrencyTaxCodes.IsUsd(payment.DocCurrency))
            return null;

        var total = payment.DocTotal;

        if (payment.CashSum > 0m && payment.CashSumFC > 0m && payment.CashSumFC != payment.CashSum)
            return Math.Round(total * payment.CashSumFC / payment.CashSum, 2);

        var dollars = payment.PaymentInvoices?.Sum(invoice => invoice.SumApplied) ?? 0m;
        var own = payment.PaymentInvoices?.Sum(invoice => invoice.SumAppliedFC) ?? 0m;

        return dollars > 0m && own > 0m && Math.Abs(total - dollars) < Math.Abs(total - own)
            ? Math.Round(total * own / dollars, 2)
            : total;
    }
}
