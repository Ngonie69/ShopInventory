using ShopInventory.Web.Common;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.DesktopSalesDay;

// The namespace deliberately is not ...Features.DesktopSales: the page class is
// DesktopSales, and a namespace of the same name would shadow it wherever both
// are in scope — the page injects ILogger<DesktopSales>.

/// <summary>
/// The two summary cards at the head of /desktop-sales: how the day's sales divide between the device
/// and the back office, and what is still sitting on the device.
///
/// It is here rather than in the page because both cards had been reading a figure that answers a
/// different question, and neither could be tested where it sat.
///
/// The one rule the whole file rests on: <c>EndOfDayReportDto.UnpostedSales</c> lists every sale of the
/// day whose consolidation status is not Consolidated, and nothing else. So the day's total minus that
/// list is the consolidated count, and the list itself is the device's contents — both exactly, without
/// a second read.
/// </summary>
public static class DesktopSalesDaySummary
{
    /// <summary>One of the four counts the day divides into. <c>Family</c> is the Nocturne hue class.</summary>
    public sealed record Lane(string Name, int Count, string Family);

    /// <summary>A customer's share of what is still on the device, in <paramref name="Currency"/>.</summary>
    public sealed record PartnerValue(string CardCode, string? CardName, decimal TotalAmount, string Currency = "")
    {
        /// <summary>The customer by name where its sales carried one, else by code.</summary>
        public string Label => string.IsNullOrWhiteSpace(CardName) ? CardCode : CardName.Trim();

        /// <summary>Both, for the row's tooltip: the name it shows and the code SAP knows it by.</summary>
        public string Title => Label == CardCode ? CardCode : $"{Label} · {CardCode}";
    }

    /// <summary>
    /// The four lanes, all counting <i>sales</i>, adding up to <see cref="EndOfDayReportDto.TotalSalesCount"/>.
    /// </summary>
    /// <remarks>
    /// The consolidated lane cannot be <c>PostedInvoiceCount</c>. That counts the customers the 18:00 run
    /// raised a consolidation document for — a different unit, and zero for a day whose sales reached SAP
    /// one invoice at a time, which is how the till and van routes post. A day of three such sales drew
    /// four empty lanes under a tally of three.
    /// </remarks>
    public static List<Lane> Lanes(EndOfDayReportDto? report)
    {
        if (report == null)
        {
            return new();
        }

        var listed = report.UnpostedSales;
        var failed = listed.Count(s => Is(s.ConsolidationStatus, "Failed"));
        var excluded = listed.Count(s => Is(s.ConsolidationStatus, "Excluded"));

        // Whatever the unposted list does not explain is still awaiting close, so an unmapped status
        // lands in the lane the Consolidate button acts on rather than vanishing from the strip.
        var awaiting = Math.Max(0, report.UnpostedInvoiceCount - failed - excluded);

        return new()
        {
            new Lane("Awaiting close", awaiting, "ops-fam-accent"),
            new Lane("Consolidated", ConsolidatedCount(report), "ops-fam-good"),
            new Lane("Failed", failed, "ops-fam-bad"),
            new Lane("Excluded", excluded, "ops-fam-neutral")
        };
    }

    /// <summary>Sales the day no longer owes SAP a document for.</summary>
    public static int ConsolidatedCount(EndOfDayReportDto? report) =>
        report == null ? 0 : Math.Max(0, report.TotalSalesCount - report.UnpostedInvoiceCount);

    /// <summary>
    /// The day's money a currency at a time, USD first, as the API states it.
    /// </summary>
    /// <remarks>
    /// The tills sell in ZiG as well as USD, and the report's top-level totals add the two together. An
    /// API from before the split states no currencies; its day is then taken as one, in
    /// <paramref name="fallbackCurrency"/> — what the page used to label it with — rather than shown as
    /// nothing.
    /// </remarks>
    public static List<EndOfDayCurrencyTotalDto> Currencies(EndOfDayReportDto? report, string? fallbackCurrency = null)
    {
        if (report == null)
        {
            return new();
        }

        if (report.CurrencyTotals.Count > 0)
        {
            // Re-keyed here as well, so an API that still keeps "ZWG" and "ZiG" apart shows one ZiG line.
            return SaleCurrency.InReadingOrder(
                    report.CurrencyTotals
                        .GroupBy(c => SaleCurrency.Key(c.Currency, string.Empty))
                        .Select(g => g.Count() == 1 ? g.First() : Merge(g.Key, g.ToList())),
                    c => SaleCurrency.Key(c.Currency, string.Empty))
                .ToList();
        }

        if (report.TotalSalesCount == 0)
        {
            return new();
        }

        return new()
        {
            new EndOfDayCurrencyTotalDto
            {
                Currency = fallbackCurrency ?? string.Empty,
                SalesCount = report.TotalSalesCount,
                TotalSalesAmount = report.TotalSalesAmount,
                TotalVatAmount = report.TotalVatAmount,
                TotalAmountPaid = report.TotalAmountPaid,
                TotalCreditedAmount = report.TotalCreditedAmount,
                TotalNetOfCredits = report.TotalNetOfCredits,
                CreditedSalesCount = report.CreditedSalesCount,
                FullyCreditedSalesCount = report.FullyCreditedSalesCount,
                GrossProfit = report.GrossProfit,
                CostedNetAmount = report.CostedNetAmount,
                CostedSalesCount = report.CostedSalesCount,
                MarginPercent = report.MarginPercent
            }
        };
    }

    /// <summary>
    /// What the device still holds, a currency at a time, USD first. Both ZiG spellings are one total.
    /// </summary>
    /// <remarks>
    /// One sum across the unposted rows added ZiG to dollars: a single ZiG sale of 3,000 read as
    /// "USD 3,000.00" on the device.
    /// </remarks>
    public static List<(string Currency, decimal Total)> AwaitingByCurrency(EndOfDayReportDto? report) =>
        report == null
            ? new()
            : SaleCurrency.Totals(report.UnpostedSales, s => s.Currency, s => s.Amount, blank: string.Empty);

    /// <summary>
    /// What the device still holds, as the card states it: "USD 140.00 · ZiG 3,000.00"; the
    /// <paramref name="fallbackCurrency"/> labels rows from an older API that sent none.
    /// </summary>
    public static string AwaitingText(EndOfDayReportDto? report, string? fallbackCurrency = null) =>
        SaleCurrency.MoneyByCurrency(AwaitingByCurrency(report)
            .Select(t => (t.Currency.Length == 0 ? fallbackCurrency ?? string.Empty : t.Currency, t.Total)));

    /// <summary>
    /// The customers that value is made of: dollars first, then each other currency, largest first within
    /// each, and up to <paramref name="take"/> of each currency.
    /// </summary>
    /// <remarks>
    /// Built from the unposted rows, not from <c>BusinessPartnerSummaries</c>, which is the whole day
    /// including everything already consolidated. Under a headline that is deliberately not the day's
    /// total, the day-wide breakdown put a customer and a four-figure amount beneath "USD 0.00".
    /// <para>
    /// Never ranked by amount across currencies: a ZiG amount is twenty-odd times its dollar worth, so
    /// the shops' ZiG accounts would always come top and push every dollar customer off the card.
    /// </para>
    /// </remarks>
    public static List<PartnerValue> OnDevice(EndOfDayReportDto? report, int take = 5) =>
        report == null
            ? new()
            : SaleCurrency.InReadingOrder(
                    report.UnpostedSales.GroupBy(s => SaleCurrency.Key(s.Currency, string.Empty)),
                    g => g.Key)
                .SelectMany(currency => currency
                    .GroupBy(s => s.CardCode)
                    .Select(g => new PartnerValue(g.Key, g.First().CardName, g.Sum(s => s.Amount), currency.Key))
                    .Where(p => p.TotalAmount > 0)
                    .OrderByDescending(p => p.TotalAmount)
                    .ThenBy(p => p.CardCode, StringComparer.Ordinal)
                    .Take(take))
                .ToList();

    /// <summary>Two spellings of one currency as one entry. Gross profit is known if either part's is.</summary>
    private static EndOfDayCurrencyTotalDto Merge(string currency, List<EndOfDayCurrencyTotalDto> parts)
    {
        var costed = parts.Where(p => p.GrossProfit is not null).ToList();
        decimal? profit = costed.Count == 0 ? null : costed.Sum(p => p.GrossProfit!.Value);
        decimal? costedNet = costed.Count == 0 ? null : costed.Sum(p => p.CostedNetAmount ?? 0m);

        return new EndOfDayCurrencyTotalDto
        {
            Currency = currency,
            SalesCount = parts.Sum(p => p.SalesCount),
            TotalSalesAmount = parts.Sum(p => p.TotalSalesAmount),
            TotalVatAmount = parts.Sum(p => p.TotalVatAmount),
            TotalAmountPaid = parts.Sum(p => p.TotalAmountPaid),
            TotalCreditedAmount = parts.Sum(p => p.TotalCreditedAmount),
            TotalNetOfCredits = parts.Sum(p => p.TotalNetOfCredits),
            CreditedSalesCount = parts.Sum(p => p.CreditedSalesCount),
            FullyCreditedSalesCount = parts.Sum(p => p.FullyCreditedSalesCount),
            GrossProfit = profit,
            CostedNetAmount = costedNet,
            CostedSalesCount = parts.Sum(p => p.CostedSalesCount),
            MarginPercent = profit is { } gp && costedNet is { } net && net != 0
                ? decimal.Round(gp / net * 100m, 1, MidpointRounding.AwayFromZero)
                : null
        };
    }

    private static bool Is(string? status, string value) =>
        string.Equals(status, value, StringComparison.OrdinalIgnoreCase);
}
