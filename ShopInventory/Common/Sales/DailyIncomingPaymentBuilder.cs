using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Common.Sales;

/// <summary>
/// What was paid against one invoice, by the SAP payment sum it belongs in.
/// </summary>
public readonly record struct TenderSplit(decimal Cash, decimal Transfer, decimal Credit)
{
    public decimal Total => Cash + Transfer + Credit;

    public TenderSplit Add(TenderSplit other) =>
        new(Cash + other.Cash, Transfer + other.Transfer, Credit + other.Credit);
}

/// <summary>
/// What one method of payment paid against an invoice. Each method goes to SAP on a document of its own.
/// </summary>
/// <param name="Method">The method's reporting name (<see cref="TenderTypes.ReportingName"/>).</param>
/// <param name="Amount">What it paid, in the one payment sum the method belongs in.</param>
public sealed record MethodPart(string Method, TenderSplit Amount);

/// <summary>
/// Either what each method of payment paid, or the reason that isn't known.
/// </summary>
public sealed class TenderSplitResult
{
    private TenderSplitResult(IReadOnlyList<MethodPart>? parts, string? reason)
    {
        Parts = parts ?? [];
        Split = parts?.Aggregate(new TenderSplit(0m, 0m, 0m), (sum, part) => sum.Add(part.Amount));
        Reason = reason;
    }

    /// <summary>One part for each method that paid something, cash first. Empty when nothing maps.</summary>
    public IReadOnlyList<MethodPart> Parts { get; }

    /// <summary>The parts added together by payment sum.</summary>
    public TenderSplit? Split { get; }

    public string? Reason { get; }

    public bool IsMapped => Split is not null;

    /// <summary>Several payments in one method are one part: they share a document.</summary>
    public static TenderSplitResult Mapped(IEnumerable<MethodPart> parts) =>
        new(
            parts
                .GroupBy(part => part.Method, StringComparer.OrdinalIgnoreCase)
                .Select(method => new MethodPart(
                    method.Key,
                    method.Aggregate(new TenderSplit(0m, 0m, 0m), (sum, part) => sum.Add(part.Amount))))
                .Where(part => part.Amount.Total != 0m)
                .OrderBy(part => DailyIncomingPaymentBuilder.MethodOrder(part.Method))
                .ToList(),
            null);

    public static TenderSplitResult NotMapped(string reason) => new(null, reason);
}

/// <summary>
/// The G/L accounts a payment is sent with: one for cash, one for everything else.
/// </summary>
public readonly record struct PaymentAccounts(string CashAccount, string ElectronicAccount)
{
    public static PaymentAccounts From(IncomingPaymentGlMappingEntity mapping) =>
        new(mapping.CashAccount.Trim(), mapping.ElectronicAccount.Trim());
}

/// <summary>
/// Turns a day's till, vending, van and consolidated invoices into the SAP incoming payments that settle
/// them for a business partner, one for each method of payment.
/// </summary>
/// <remarks>
/// <para>
/// SAP stores payment means as separate sums on a document, not as a type field: cash goes in CashSum, the
/// wallets and swipes in TransferSum. One document could carry both, but Ecocash, Innbucks and swipe would
/// then be a single figure nobody can check against a wallet or bank statement. So each method has its own
/// document, and a sale paid two ways is on two.
/// </para>
/// <para>
/// Every account is named, from the partner's <see cref="IncomingPaymentGlMappingEntity"/>. Left unset,
/// SAP applies its default, 700300, which is the factory's cash on hand.
/// </para>
/// </remarks>
public static class DailyIncomingPaymentBuilder
{
    /// <summary>The longest Remarks SAP keeps on a payment.</summary>
    private const int MaxRemarksLength = 254;

    /// <summary>The longest JournalRemarks SAP keeps.</summary>
    private const int MaxJournalRemarksLength = 50;

    /// <summary>
    /// The payment's business key. It goes at the start of the SAP Remarks, and a lost reply is
    /// resolved by looking for it there, so no two of a day's payments may share one.
    /// </summary>
    public static string ReferenceFor(DateTime paymentDate, string cardCode, string method) =>
        $"{DayReferenceFor(paymentDate, cardCode)}-{method.Trim().ToUpperInvariant()}";

    /// <summary>
    /// What all of a partner's payments for a day share: their SAP Reference, and what the email tells the
    /// cash holders to quote.
    /// </summary>
    public static string DayReferenceFor(DateTime paymentDate, string cardCode) =>
        $"DAYPAY-{paymentDate:yyyyMMdd}-{cardCode.Trim()}";

    /// <summary>Where a method comes among a day's payments: cash first, then as the till lists them.</summary>
    public static int MethodOrder(string method) =>
        Array.IndexOf(TenderTypes.SupportedTenders, method) is var index and >= 0
            ? index
            : TenderTypes.SupportedTenders.Length;

    /// <summary>
    /// What a till or vending sale paid, by tender.
    /// </summary>
    /// <param name="sale">
    /// The sale, whose <c>PaymentMethod</c> decides the payment sum — or, for a sale paid several ways,
    /// whose <see cref="DesktopSaleEntity.Payments"/> do, which must have been read with it.
    /// </param>
    /// <remarks>
    /// A sale paid several ways is settled from its payments' amounts, which are net of change and add up
    /// to its total: cash to CashSum, card and wallets to TransferSum, as a single-tender sale's would be.
    /// One payment that maps to no SAP payment means leaves the whole sale unmapped, named in the reason —
    /// settling the rest would book a sale as part paid when it was paid in full. A sale paid one way keeps
    /// its <c>AmountPaid</c>, as it always has.
    /// </remarks>
    public static TenderSplitResult SplitSale(DesktopSaleEntity sale)
    {
        if (!SalePayments.IsSplit(sale.PaymentMethod))
        {
            return SplitAmount(sale.PaymentMethod, sale.AmountPaid);
        }

        if (sale.Payments.Count == 0)
        {
            return TenderSplitResult.NotMapped(
                "The sale was paid several ways but its payments were not read, so it cannot be settled automatically.");
        }

        var parts = new List<MethodPart>();
        foreach (var (payment, index) in SalePayments.Of(sale).Select((payment, index) => (payment, index)))
        {
            var part = SplitAmount(payment.Tender, payment.Amount);
            if (!part.IsMapped)
            {
                return TenderSplitResult.NotMapped(
                    $"Payment {index + 1} of {sale.Payments.Count} ({DescribeTender(payment)} {payment.Amount:0.00}): {part.Reason}");
            }

            parts.AddRange(part.Parts);
        }

        return TenderSplitResult.Mapped(parts);
    }

    /// <summary>
    /// Whether a line lands in more than one payment sum — cash and transfer — so that reducing it to what
    /// an invoice still owes would mean choosing which tender gave the refund. Only a line on a payment for
    /// <see cref="DailyIncomingPaymentEntity.AllMethods"/> can.
    /// </summary>
    public static bool SpansSums(TenderSplit split) =>
        (split.Cash != 0m ? 1 : 0) + (split.Transfer != 0m ? 1 : 0) + (split.Credit != 0m ? 1 : 0) > 1;

    private static string DescribeTender(SalePayment payment) =>
        string.IsNullOrWhiteSpace(payment.Tender) ? "no tender" : payment.Tender.Trim();

    /// <summary>
    /// Which tender an online van sale was paid in. The amount is decided later, from the SAP invoice.
    /// </summary>
    /// <remarks>
    /// The amount here only marks the tender. The line pays the invoice's open balance instead (see
    /// <see cref="DailyIncomingPaymentLineEntity.PayOpenBalance"/>), because the reservation's value is
    /// net of VAT. A handset built before the payment picker records no tender. That counts as cash,
    /// which cannot misplace money, because a van's two accounts are the same account.
    /// </remarks>
    public static TenderSplitResult SplitReservation(StockReservationEntity reservation)
    {
        var amount = Math.Max(reservation.TotalValue, 0.01m);
        return string.IsNullOrWhiteSpace(reservation.PaymentMethod)
            ? SplitAmount(TenderTypes.Cash, amount)
            : SplitAmount(reservation.PaymentMethod, amount);
    }

    /// <summary>
    /// What an older desktop app consolidated invoice was paid, by tender.
    /// </summary>
    /// <param name="consolidation">The consolidation whose invoice is being settled.</param>
    /// <param name="linkedSales">The desktop sales recorded against it.</param>
    /// <remarks>
    /// A consolidation also folds in fiscalised queue entries. Those are never saved as sales, so they
    /// have no rows here. The consolidation always treated each one as paid in full in cash, so what the
    /// linked sales do not account for is taken as cash. Any sale whose tender cannot be mapped makes the
    /// whole invoice unmappable: settling the rest would leave it part paid, and guessing cash is exactly
    /// the error this replaces.
    /// </remarks>
    public static TenderSplitResult SplitConsolidation(
        SaleConsolidationEntity consolidation,
        IReadOnlyCollection<DesktopSaleEntity> linkedSales)
    {
        var parts = new List<MethodPart>();

        foreach (var sale in linkedSales.Where(sale => sale.AmountPaid > 0))
        {
            var part = SplitSale(sale);
            if (!part.IsMapped)
            {
                return TenderSplitResult.NotMapped($"Sale {sale.ExternalReferenceId}: {part.Reason}");
            }

            parts.AddRange(part.Parts);
        }

        var queued = consolidation.TotalAmount - linkedSales.Sum(sale => sale.TotalAmount);
        if (queued > 0)
        {
            parts.Add(new MethodPart(TenderTypes.Cash, new TenderSplit(queued, 0m, 0m)));
        }

        return TenderSplitResult.Mapped(parts);
    }

    /// <summary>
    /// Shares what an invoice still owes between the lines that have yet to pay it, one for each method.
    /// </summary>
    /// <remarks>
    /// When the invoice owes less than they add up to, each is reduced in proportion. A credit on a sale paid
    /// several ways does not record which method the refund left as, and this is the rule the reports use to
    /// net one by tender, so SAP and the reports agree. Reducing only the last to post would take the whole
    /// credit off whichever method that happened to be.
    /// </remarks>
    public static IReadOnlyList<TenderSplit> ShareOut(decimal openBalance, IReadOnlyList<TenderSplit> unpaid)
    {
        if (unpaid.Sum(part => part.Total) <= openBalance)
        {
            return unpaid;
        }

        var shares = SalePayments.Apportion(Math.Max(0m, openBalance), unpaid.Select(part => part.Total).ToList());
        return unpaid.Select((part, index) => CapTo(part, shares[index])).ToList();
    }

    /// <summary>
    /// Reduces a till or vending sale's split so it applies no more than the invoice still owes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The usual reason an invoice owes less than was paid is a credit memo raised against it for a
    /// return, or a single-tender sale's change: its <c>AmountPaid</c> is what was handed over.
    /// </para>
    /// <para>
    /// A sale paid into one payment sum has no choice about which to reduce: the refund left the till as
    /// the same tender. A line in more than one (<see cref="SpansSums"/>) does not record which tender a
    /// refund left as, so each sum is reduced in proportion to what it paid, as <see cref="ShareOut"/>
    /// does between methods.
    /// </para>
    /// </remarks>
    public static TenderSplit CapTo(TenderSplit split, decimal openBalance)
    {
        if (openBalance <= 0m)
        {
            return new TenderSplit(0m, 0m, 0m);
        }

        var excess = split.Total - openBalance;
        if (excess <= 0m)
        {
            return split;
        }

        if (SpansSums(split))
        {
            var shares = SalePayments.Apportion(openBalance, [split.Cash, split.Transfer, split.Credit]);
            return new TenderSplit(shares[0], shares[1], shares[2]);
        }

        var credit = Math.Max(0m, split.Credit - excess);
        excess -= split.Credit - credit;
        var transfer = Math.Max(0m, split.Transfer - excess);
        excess -= split.Transfer - transfer;
        var cash = Math.Max(0m, split.Cash - excess);

        return new TenderSplit(cash, transfer, credit);
    }

    /// <summary>
    /// Builds the SAP incoming payment for one method of a business partner's day from its claimed lines.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Card money stays recorded on the lines as card money, so reports can still tell a swipe from a
    /// wallet. It reaches SAP as transfer money: the acquirer pays the bank, and this company database
    /// has no credit card records. So wallets and swipes both fill TransferSum and name the partner's
    /// electronic account, each on its own document, and no payment carries a card line.
    /// </para>
    /// <para>
    /// The SAP Reference is the day's, without the method, so looking it up finds all of the day's payments
    /// together. The method is in the Remarks and the journal remark.
    /// </para>
    /// </remarks>
    public static CreateIncomingPaymentRequest BuildRequest(
        DailyIncomingPaymentEntity payment,
        PaymentAccounts accounts)
    {
        if (string.IsNullOrWhiteSpace(accounts.CashAccount) || string.IsNullOrWhiteSpace(accounts.ElectronicAccount))
        {
            throw new InvalidOperationException(
                $"Daily payment {payment.Reference} has no G/L account to post to, and SAP would use its default.");
        }

        var lines = payment.Lines.Where(line => line.SumApplied > 0).ToList();
        var cash = lines.Sum(line => line.CashAmount);
        var transferSum = lines.Sum(line => line.TransferAmount + line.CreditAmount);
        var date = payment.PaymentDate.ToString("yyyy-MM-dd");
        var what = payment.Method == DailyIncomingPaymentEntity.AllMethods
            ? "daily payment"
            : $"daily {payment.Method} payment";

        var request = new CreateIncomingPaymentRequest
        {
            CardCode = payment.CardCode,
            DocDate = date,
            Remarks = Truncate($"{payment.Reference}: {what} for {lines.Count} invoice(s)", MaxRemarksLength),
            CounterReference = DayReferenceFor(payment.PaymentDate, payment.CardCode),
            JournalRemarks = Truncate(payment.Reference, MaxJournalRemarksLength),
            ClientRequestId = payment.Reference,
            CashSum = cash,
            TransferSum = transferSum,
            PaymentInvoices = lines
                .Select(line => new PaymentInvoiceRequest
                {
                    DocEntry = line.InvoiceDocEntry,
                    SumApplied = line.SumApplied
                })
                .ToList()
        };

        if (cash > 0m)
        {
            request.CashAccount = accounts.CashAccount;
        }

        if (transferSum > 0m)
        {
            // The individual wallet references stay on the sales. SAP's transfer reference is too short
            // to hold a day's worth of them.
            request.TransferDate = date;
            request.TransferAccount = accounts.ElectronicAccount;
        }

        return request;
    }

    private static TenderSplitResult SplitAmount(string? paymentMethod, decimal amount)
    {
        var paymentSum = TenderTypes.ToPaymentSum(paymentMethod);

        if (paymentSum is null)
        {
            // No guess. Defaulting an unrecognised tender to cash puts money in the wrong SAP account
            // without anyone noticing.
            return TenderSplitResult.NotMapped(
                string.IsNullOrWhiteSpace(paymentMethod)
                    ? "The sale records no payment method, so it cannot be settled automatically."
                    : $"Payment method '{paymentMethod}' does not map to a SAP payment means.");
        }

        return TenderSplitResult.Mapped([new MethodPart(TenderTypes.ReportingName(paymentMethod), paymentSum switch
        {
            PaymentSum.Cash => new TenderSplit(amount, 0m, 0m),
            PaymentSum.Transfer => new TenderSplit(0m, amount, 0m),
            _ => new TenderSplit(0m, 0m, amount)
        })]);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
