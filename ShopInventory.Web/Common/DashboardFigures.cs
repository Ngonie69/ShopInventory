using ShopInventory.Web.Services;

namespace ShopInventory.Web.Common;

/// <summary>
/// The day-over-day figures more than one dashboard reports.
///
/// These lived inline on the old combined dashboard. The administrator's page
/// still shows them and the cashier's page will lead with them, so they sit
/// here rather than being copied a second and third time — and
/// <see cref="BuildTrend"/> becomes something a test can reach.
/// </summary>
public static class DashboardFigures
{
    /// <summary>The invoice date-range API clamps a page to 100 rows.</summary>
    private const int InvoicePageSize = 100;

    /// <summary>
    /// How far the value total will chase a busy day. A day past a thousand
    /// invoices reports the count in full and the value of the first thousand;
    /// walking further costs more than the figure is worth on a page that is
    /// read at a glance.
    /// </summary>
    private const int MaxInvoiceStatPages = 10;

    /// <summary>
    /// Invoices raised on one day, and what they came to.
    /// </summary>
    /// <param name="invoiceService">
    /// Handed in rather than injected, which is what lets a test reach this at all — the class
    /// exists so the dashboard's arithmetic is not a third copy buried in a component.
    /// </param>
    /// <param name="date">
    /// The day to report on. It is both ends of the range the API is asked for, so a day is the
    /// smallest and the largest window this answers.
    /// </param>
    /// <param name="includeValue">
    /// False asks only for the count, with the smallest page that still returns
    /// an authoritative total — which is all a comparison day needs.
    /// </param>
    public static async Task<(int Count, decimal Total)> GetInvoiceDayTotalsAsync(
        IInvoiceService invoiceService,
        DateTime date,
        bool includeValue)
    {
        ArgumentNullException.ThrowIfNull(invoiceService);

        // Shared by every open dashboard: the value walks up to ten pages of SAP invoices.
        var figures = await SharedFigures.GetAsync(
            $"invoices:{date:yyyy-MM-dd}:{(includeValue ? "value" : "count")}",
            SharedFigures.LifetimeFor(date),
            () => ReadInvoiceDayTotalsAsync(invoiceService, date, includeValue));

        return figures is null ? (0, 0m) : (figures.Count, figures.Total);
    }

    private static async Task<DayFigures?> ReadInvoiceDayTotalsAsync(
        IInvoiceService invoiceService,
        DateTime date,
        bool includeValue)
    {
        var response = await invoiceService.GetInvoicesByDateRangeAsync(
            date, date, page: 1, pageSize: includeValue ? InvoicePageSize : 1);

        if (response == null) return null;

        // TotalCount comes from a separate count query, so it is accurate even
        // though the API clamps a page to 100 rows.
        var count = response.TotalCount;
        if (!includeValue) return new DayFigures(count, 0m);

        var total = response.Invoices?.Sum(invoice => invoice.DocTotal) ?? 0m;
        var fetched = response.Invoices?.Count ?? 0;

        // A day busier than one page needs following pages before the value
        // total covers the same invoices the count describes.
        for (var page = 2; fetched < count && page <= MaxInvoiceStatPages; page++)
        {
            var next = await invoiceService.GetInvoicesByDateRangeAsync(
                date, date, page: page, pageSize: InvoicePageSize);

            if (next?.Invoices is not { Count: > 0 }) break;

            total += next.Invoices.Sum(invoice => invoice.DocTotal);
            fetched += next.Invoices.Count;
        }

        return new DayFigures(count, total);
    }

    /// <summary>
    /// Payments received on one day, and what they came to in each currency, dollars first. The endpoint is
    /// unpaged, so one call covers it.
    /// </summary>
    /// <remarks>
    /// Customers pay in US dollars and in ZiG, and a ZiG is worth a few US cents, so one figure added across
    /// the two would be neither. Nothing here converts. An invoice's <c>DocTotal</c> is different: SAP states
    /// that in US dollars whatever currency the invoice is in.
    /// </remarks>
    public static async Task<(int Count, IReadOnlyList<(string Currency, decimal Total)> Totals)> GetPaymentDayTotalsAsync(
        IPaymentService paymentService,
        DateTime date)
    {
        ArgumentNullException.ThrowIfNull(paymentService);

        var figures = await SharedFigures.GetAsync(
            $"payments:{date:yyyy-MM-dd}",
            SharedFigures.LifetimeFor(date),
            async () =>
            {
                var response = await paymentService.GetPaymentsByDateAsync(date);
                return response?.Payments == null
                    ? null
                    : new PaymentDayFigures(
                        response.Payments.Count,
                        SaleCurrency.Totals(
                            response.Payments,
                            payment => PortalMoney.Key(payment.DocCurrency),
                            payment => payment.DocTotalInDocumentCurrency ?? payment.DocTotal));
            });

        return figures is null ? (0, []) : (figures.Count, figures.Totals);
    }

    private sealed record DayFigures(int Count, decimal Total);

    private sealed record PaymentDayFigures(int Count, IReadOnlyList<(string Currency, decimal Total)> Totals);

    /// <summary>
    /// A line for each currency, "USD 1,200.00" then "ZiG 30,500.00", and "USD 0.00" when there is nothing to
    /// total.
    /// </summary>
    public static IReadOnlyList<string> MoneyLines(IReadOnlyList<(string Currency, decimal Total)> totals) =>
        totals.Count == 0
            ? [SaleCurrency.Money(0m, SaleCurrency.Usd)]
            : [.. totals.Select(total => SaleCurrency.Money(total.Total, total.Currency))];

    /// <summary>
    /// Day-over-day change in document count. Returns no text when neither day
    /// has any documents, and an absolute delta when yesterday gives nothing to
    /// divide by.
    /// </summary>
    public static (string? Text, int Direction) BuildTrend(int today, int yesterday)
    {
        if (today == 0 && yesterday == 0) return (null, 0);
        if (yesterday == 0) return ($"+{today}", 1);

        var change = Math.Round((today - yesterday) / (double)yesterday * 100d);
        return ($"{Math.Abs(change):N0}%", Math.Sign(change));
    }
}
