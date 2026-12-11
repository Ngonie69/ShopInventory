using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Sales;

/// <summary>
/// One way a sale was paid.
/// </summary>
/// <param name="Tender">The tender as stored: canonical on a split sale's rows, as the till wrote it on an older header.</param>
/// <param name="Reference">The wallet confirmation or slip number, if any.</param>
/// <param name="Amount">What this tender paid toward the sale, net of change.</param>
/// <param name="Tendered">What the customer handed over in it, when the till said; cash only.</param>
public sealed record SalePayment(string? Tender, string? Reference, decimal Amount, decimal? Tendered = null);

/// <summary>
/// The part of one sale's money that was taken in one reporting tender.
/// </summary>
/// <param name="Tender">The tender's reporting name (<see cref="TenderTypes.ReportingName"/>).</param>
/// <param name="Amount">The sum of the sale's payments in that tender, net of change.</param>
/// <param name="VatAmount">The sale's VAT apportioned to those payments by amount.</param>
/// <param name="CountsSale">
/// True on exactly one share of a sale — its largest — so a roll-up that is not by tender (a day, a shop,
/// an operator) counts the sale once however many tenders paid it. A roll-up by tender counts every share.
/// </param>
/// <param name="WithoutReference">How many of those payments carry no reference.</param>
public sealed record TenderShare(string Tender, decimal Amount, decimal VatAmount, bool CountsSale, int WithoutReference);

/// <summary>
/// How a till sale was paid: one tender on the header, or several in <see cref="DesktopSaleEntity.Payments"/>.
/// </summary>
/// <remarks>
/// <para>
/// A split sale (part cash, part EcoCash) stores <c>PaymentMethod = "Split"</c> on its header and its
/// tenders as rows. Nothing was backfilled, so a sale paid one way has no rows, and every reader that
/// groups money by tender asks here rather than reading the header: <see cref="Of(DesktopSaleEntity)"/>
/// gives the rows of a split sale and one row made from the header — its tender, its reference, its
/// <c>TotalAmount</c> — for any other.
/// </para>
/// <para>
/// <b>Counting.</b> Money is never counted twice: a split sale's payments add up to its total. A sale
/// is counted once in every total and every roll-up that is not by tender, and once under each tender
/// that paid part of it in a roll-up by tender — so a cash-and-EcoCash sale is one of the day's sales,
/// one of the cash sales and one of the EcoCash sales, and the tender counts add up to more than the
/// day's. <see cref="TenderShare.CountsSale"/> is how a report keeps both.
/// </para>
/// <para>
/// <b>Credits.</b> A credit on a split sale is not recorded against a tender, so a report that nets
/// credits by tender splits it across the sale's payments in proportion to their amounts
/// (<see cref="Apportion"/>).
/// </para>
/// </remarks>
public static class SalePayments
{
    /// <summary>The header payment method of a sale paid several ways.</summary>
    public const string Split = "Split";

    /// <summary>The fewest payments a split sale may carry: one payment is sent as the header's tender.</summary>
    public const int MinPayments = 2;

    /// <summary>The most payments a split sale may carry.</summary>
    public const int MaxPayments = 20;

    /// <summary>
    /// How far a split sale's payments may be from the total the server works out. The till's basket and
    /// the server's can round a cent apart per line; within this the cash payment absorbs the difference.
    /// </summary>
    public const decimal Tolerance = 0.05m;

    /// <summary>Whether a header payment method marks a sale paid several ways.</summary>
    public static bool IsSplit(string? paymentMethod) =>
        string.Equals(paymentMethod?.Trim(), Split, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How the sale was paid, in the order the till sent the payments.
    /// </summary>
    /// <remarks>
    /// Needs <see cref="DesktopSaleEntity.Payments"/> loaded for a split sale. One that was not loaded comes
    /// back as a single <c>Split</c> payment — which no SAP payment means or ZIMRA money type accepts, so a
    /// caller that forgot the include fails loudly rather than booking the sale as one tender.
    /// </remarks>
    public static IReadOnlyList<SalePayment> Of(DesktopSaleEntity sale) =>
        Of(sale.PaymentMethod, sale.PaymentReference, sale.TotalAmount, FromRows(sale.Payments));

    /// <summary>
    /// How a sale was paid, from its header and whatever payment rows were read with it.
    /// </summary>
    public static IReadOnlyList<SalePayment> Of(
        string? paymentMethod,
        string? paymentReference,
        decimal totalAmount,
        IEnumerable<SalePayment>? stored)
    {
        if (IsSplit(paymentMethod))
        {
            var rows = stored?.ToList() ?? [];
            if (rows.Count > 0)
            {
                return rows;
            }
        }

        return [new SalePayment(paymentMethod, paymentReference, totalAmount)];
    }

    /// <summary>A split sale's stored rows, in payment order.</summary>
    public static IReadOnlyList<SalePayment> FromRows(IEnumerable<DesktopSalePaymentEntity>? rows) =>
        (rows ?? [])
            .OrderBy(row => row.LineNum)
            .ThenBy(row => row.Id)
            .Select(row => new SalePayment(row.Tender, row.Reference, row.Amount, row.Tendered))
            .ToList();

    /// <summary>
    /// The tenders, as a person reads them: "Cash + Ecocash". A sale paid one way is just its tender.
    /// </summary>
    public static string Describe(IReadOnlyList<SalePayment> payments) =>
        string.Join(" + ", payments
            .Select(payment => TenderTypes.ReportingName(payment.Tender))
            .Distinct(StringComparer.Ordinal));

    /// <summary>
    /// The payments with their amounts: "Cash 20.00 + Ecocash 14.50 (MP2611…)".
    /// </summary>
    public static string DescribeWithAmounts(IReadOnlyList<SalePayment> payments) =>
        string.Join(" + ", payments.Select(payment =>
        {
            var text = $"{payment.Tender?.Trim()} {payment.Amount.ToString("0.00", CultureInfo.InvariantCulture)}";
            return string.IsNullOrWhiteSpace(payment.Reference) ? text : $"{text} ({payment.Reference.Trim()})";
        }));

    /// <summary>
    /// The sale's money by reporting tender, its VAT apportioned by amount, its largest share carrying the sale.
    /// </summary>
    /// <remarks>
    /// Payments in the same tender are added together, so two EcoCash payments are one share. The shares
    /// add up to the payments' total and the VAT shares to <paramref name="vatAmount"/>, to the cent.
    /// </remarks>
    public static IReadOnlyList<TenderShare> ByTender(IReadOnlyList<SalePayment> payments, decimal vatAmount)
    {
        var groups = payments
            .GroupBy(payment => TenderTypes.ReportingName(payment.Tender), StringComparer.Ordinal)
            .Select(group => (
                Tender: group.Key,
                Amount: group.Sum(payment => payment.Amount),
                WithoutReference: group.Count(payment => string.IsNullOrWhiteSpace(payment.Reference))))
            .ToList();

        if (groups.Count == 0)
        {
            return [];
        }

        var vat = Apportion(vatAmount, groups.Select(group => group.Amount).ToList());
        var carrier = LargestIndex(groups.Select(group => group.Amount).ToList());

        return groups
            .Select((group, index) => new TenderShare(group.Tender, group.Amount, vat[index], index == carrier, group.WithoutReference))
            .ToList();
    }

    /// <summary>
    /// Splits an amount across parts in proportion to their weights, rounded to the cent, with the
    /// rounding left on the largest part so the pieces add up to the amount exactly.
    /// </summary>
    /// <remarks>
    /// Used for a sale's VAT across its tenders and for a credit on a split sale, which is not recorded
    /// against any one tender. Weights that are all zero split nothing: the whole amount goes to the first.
    /// </remarks>
    public static decimal[] Apportion(decimal amount, IReadOnlyList<decimal> weights)
    {
        var parts = new decimal[weights.Count];
        if (weights.Count == 0)
        {
            return parts;
        }

        var whole = weights.Sum();
        if (whole == 0m)
        {
            parts[0] = amount;
            return parts;
        }

        for (var index = 0; index < weights.Count; index++)
        {
            parts[index] = Math.Round(amount * weights[index] / whole, 2, MidpointRounding.AwayFromZero);
        }

        parts[LargestIndex(weights)] += amount - parts.Sum();
        return parts;
    }

    /// <summary>
    /// The stored payments of the split sales among <paramref name="sales"/>, by sale id, in payment order.
    /// </summary>
    /// <remarks>
    /// For a report that groups sales in the database: it groups the sales paid one way as it always did
    /// (<see cref="WithOneTender"/>), reads the split sales' headers itself, and takes their money from
    /// here. One query whatever the number of split sales.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<int, IReadOnlyList<SalePayment>>> ForSalesAsync(
        IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken)
    {
        var rows = await sales
            .WithSeveralTenders()
            .SelectMany(sale => sale.Payments)
            .Select(row => new { row.DesktopSaleId, row.Id, row.LineNum, row.Tender, row.Reference, row.Amount, row.Tendered })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(row => row.DesktopSaleId)
            .ToDictionary(
                sale => sale.Key,
                sale => (IReadOnlyList<SalePayment>)sale
                    .OrderBy(row => row.LineNum)
                    .ThenBy(row => row.Id)
                    .Select(row => new SalePayment(row.Tender, row.Reference, row.Amount, row.Tendered))
                    .ToList());
    }

    /// <summary>
    /// The sales among these paid one way. A split sale's money is read from its payments instead.
    /// </summary>
    public static IQueryable<DesktopSaleEntity> WithOneTender(this IQueryable<DesktopSaleEntity> sales) =>
        sales.Where(sale => sale.PaymentMethod == null || sale.PaymentMethod != Split);

    /// <summary>The sales among these paid several ways.</summary>
    public static IQueryable<DesktopSaleEntity> WithSeveralTenders(this IQueryable<DesktopSaleEntity> sales) =>
        sales.Where(sale => sale.PaymentMethod == Split);

    /// <summary>The first of the largest values.</summary>
    private static int LargestIndex(IReadOnlyList<decimal> values)
    {
        var largest = 0;
        for (var index = 1; index < values.Count; index++)
        {
            if (values[index] > values[largest])
            {
                largest = index;
            }
        }

        return largest;
    }
}
