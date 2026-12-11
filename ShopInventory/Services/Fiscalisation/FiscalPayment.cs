namespace ShopInventory.Services.Fiscalisation;

/// <summary>
/// How a receipt was paid, as it is declared to ZIMRA: a money type and, for a receipt paid several ways,
/// how much of it that money type paid.
/// </summary>
/// <param name="Type">The money type.</param>
/// <param name="Amount">
/// What it paid, net of change. Null on the one payment of a receipt paid one way, which pays the whole
/// receipt.
/// </param>
public sealed record FiscalPayment(MoneyType Type, decimal? Amount = null)
{
    /// <summary>
    /// A receipt paid one way, or null when no tender was captured — which the receipt declares as cash.
    /// </summary>
    public static IReadOnlyList<FiscalPayment>? OneWay(MoneyType? type) =>
        type is { } known ? [new FiscalPayment(known)] : null;

    /// <summary>
    /// The payments as the receipt declares them: one per money type, in the order each first appears,
    /// with nothing that paid nothing.
    /// </summary>
    /// <remarks>
    /// EcoCash and InnBucks are both a mobile wallet to ZIMRA, so a sale paid with both is one wallet payment
    /// on its receipt; the brands stay apart on the sale and in SAP. A receipt that comes down to one money
    /// type is a receipt paid one way.
    /// </remarks>
    public static IReadOnlyList<ReceiptPaymentApiRequest> Declared(IReadOnlyList<FiscalPayment>? payments) =>
        (payments ?? [])
            .Where(payment => payment.Amount is null or > 0m)
            .GroupBy(payment => payment.Type)
            .Select(group => new ReceiptPaymentApiRequest
            {
                PaymentType = group.Key,
                Amount = group.Sum(payment => payment.Amount ?? 0m)
            })
            .ToList();
}
