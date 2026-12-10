using ShopInventory.Common.Sales;

namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>A month's target for one outlet, as saved.</summary>
internal sealed record SalesTrackerTargetFact(
    string Business, string Code, string Label, decimal TargetExclVat, decimal TargetInclVat, int TargetDays, int SortOrder);

/// <summary>One outlet's takings on one day from one vendor in one currency.</summary>
/// <param name="Outlet">A shop's warehouse or a vending sale's business partner, trimmed and upper-cased.</param>
/// <param name="Vendor">The vending vendor's code, upper-cased; null on a shop sale.</param>
/// <param name="Date">The sale day.</param>
/// <param name="Business">"shops" or "vending".</param>
/// <param name="VendorName">The vendor's name as the sale recorded it.</param>
/// <param name="Currency">The sale's currency; dollars when blank.</param>
/// <param name="Total">The sales' total with VAT.</param>
internal sealed record SalesTrackerTakingsFact(
    DateTime Date, string Business, string Outlet, string? Vendor, string? VendorName, string? Currency, decimal Total);

/// <summary>One outlet's sales of one product on one day in one currency, before VAT.</summary>
internal sealed record SalesTrackerLineFact(
    DateTime Date, string Business, string Outlet, string ItemCode, string? Currency, decimal Quantity, decimal NetValue);

/// <summary>Everything the tracker is worked out from, read by <see cref="GetSalesTrackerHandler"/>.</summary>
/// <param name="ShopNames">A shop's name by warehouse, for a shop that sold without a target.</param>
/// <param name="PartnerNames">A vending centre's SAP name by business partner, likewise.</param>
/// <param name="ActiveVendors">Vendors on file and active, by business partner.</param>
/// <param name="VendorNames">A vendor's name by code.</param>
/// <param name="Targets">The month's saved targets.</param>
/// <param name="Takings">Sales totals by day, outlet, vendor and currency.</param>
/// <param name="Lines">Every product's units and values by day and outlet.</param>
/// <param name="ProductLinesName">The heading for the tracked products.</param>
/// <param name="Products">The tracked products, in order.</param>
/// <param name="ItemNames">An item's name by code, for the top products; the code stands in for one missing.</param>
internal sealed record SalesTrackerFacts(
    IReadOnlyList<SalesTrackerTargetFact> Targets,
    IReadOnlyList<SalesTrackerTakingsFact> Takings,
    IReadOnlyList<SalesTrackerLineFact> Lines,
    string ProductLinesName,
    IReadOnlyList<SalesTrackerProduct> Products,
    IReadOnlyDictionary<string, string> ShopNames,
    IReadOnlyDictionary<string, string> PartnerNames,
    IReadOnlyDictionary<string, int> ActiveVendors,
    IReadOnlyDictionary<string, string> VendorNames,
    IReadOnlyDictionary<string, string>? ItemNames = null);

/// <summary>
/// Works the tracker out from its facts. No database: everything it needs is handed in, so every figure
/// can be checked against a sheet worked by hand.
/// </summary>
internal static class SalesTrackerBuilder
{
    public const string TotalBusiness = "total";
    public const string ShopsTotalLabel = "Total shops";
    public const string VendingTotalLabel = "Total vending";
    public const string GrandTotalLabel = "Grand total";
    public const string AllVendingLabel = "All vending";
    public const string AllShopsLabel = "All shops";

    /// <summary>How many best sellers each ranking keeps.</summary>
    public const int TopProductsSize = 10;

    public static SalesTrackerReport Build(DateTime asOf, SalesTrackerFacts facts, DateTime generatedAtUtc)
    {
        var day = asOf.Date;
        var month = SalesTrackerCalendar.MonthOf(day);
        var daysInMonth = SalesTrackerCalendar.DaysIn(month);
        var dates = Enumerable.Range(0, day.Day).Select(offset => month.AddDays(offset)).ToList();

        // Dollars only, and only up to the day: a fact past it is a later read and not this tracker's.
        var dollars = facts.Takings.Where(fact => IsDollars(fact.Currency) && fact.Date.Date >= month && fact.Date.Date <= day).ToList();

        var shops = Outlets(SaleBusinesses.Shops, month, day, dates, facts, dollars);
        var vending = Outlets(SaleBusinesses.Vending, month, day, dates, facts, dollars);

        var shopsTotal = Total(SaleBusinesses.Shops, ShopsTotalLabel, month, day, dates, shops);
        var vendingTotal = Total(SaleBusinesses.Vending, VendingTotalLabel, month, day, dates, vending);
        var grandTotal = Total(TotalBusiness, GrandTotalLabel, month, day, dates, [.. shops, .. vending]);

        shops = WithContribution(shops, shopsTotal.TargetInclVat);
        vending = WithContribution(vending, vendingTotal.TargetInclVat);
        shopsTotal = shopsTotal with { ContributionPercent = Share(shopsTotal.TargetInclVat, grandTotal.TargetInclVat) };
        vendingTotal = vendingTotal with { ContributionPercent = Share(vendingTotal.TargetInclVat, grandTotal.TargetInclVat) };
        grandTotal = grandTotal with { ContributionPercent = grandTotal.HasTarget ? 100m : null };

        var productivity = Productivity(day, vending, vendingTotal, facts, dollars);
        var productLines = ProductLines(day, month, [.. shops, .. vending], facts);
        var otherCurrencies = OtherCurrencies(month, day, [.. shops, .. vending], facts);
        var topProducts = TopProducts(day, month, shops, vending, facts);

        return new SalesTrackerReport(
            month, day, daysInMonth, day.Day == daysInMonth, facts.Targets.Count > 0,
            shops, vending, shopsTotal, vendingTotal, grandTotal,
            productivity, productLines, otherCurrencies, topProducts, generatedAtUtc);
    }

    // ── Outlets ─────────────────────────────────────────────────────────────────────────────

    /// <summary>One business's outlets: those with a target in their order, then any other that sold.</summary>
    private static List<SalesTrackerOutlet> Outlets(
        string business, DateTime month, DateTime day, List<DateTime> dates, SalesTrackerFacts facts, List<SalesTrackerTakingsFact> dollars)
    {
        var mine = dollars.Where(fact => fact.Business == business).ToList();
        var targets = facts.Targets
            .Where(target => target.Business == business)
            .OrderBy(target => target.SortOrder)
            .ThenBy(target => target.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var targeted = targets.Select(target => target.Code).ToHashSet(StringComparer.Ordinal);
        var others = mine
            .Where(fact => !targeted.Contains(fact.Outlet))
            .GroupBy(fact => fact.Outlet, StringComparer.Ordinal)
            .Where(group => group.Sum(fact => fact.Total) != 0m)
            .Select(group => group.Key)
            .Select(code => (Code: code, Label: Name(business, code, facts)))
            .OrderBy(outlet => outlet.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return targets
            .Select(target => Outlet(business, target.Code, target.Label, target, month, day, dates, mine))
            .Concat(others.Select(other => Outlet(business, other.Code, other.Label, null, month, day, dates, mine)))
            .ToList();
    }

    private static SalesTrackerOutlet Outlet(
        string business, string code, string label, SalesTrackerTargetFact? target,
        DateTime month, DateTime day, List<DateTime> dates, List<SalesTrackerTakingsFact> takings)
    {
        var daysInMonth = SalesTrackerCalendar.DaysIn(month);
        var sales = takings
            .Where(fact => fact.Outlet == code)
            .GroupBy(fact => fact.Date.Date)
            .ToDictionary(group => group.Key, group => group.Sum(fact => fact.Total));

        var trading = target is null
            ? dates.Concat(Enumerable.Range(day.Day, daysInMonth - day.Day).Select(offset => month.AddDays(offset))).ToList()
            : SalesTrackerCalendar.TradingDays(month, target.TargetDays);
        var tradingSet = trading.ToHashSet();

        var days = new List<SalesTrackerDay>();
        var reached = 0;
        var cumulativeTarget = 0m;
        var cumulativeActual = 0m;
        foreach (var date in dates)
        {
            var isTrading = tradingSet.Contains(date);
            decimal? dayTarget = null;
            if (target is not null)
            {
                dayTarget = 0m;
                if (isTrading)
                {
                    // Each trading day's share of the month, worked from the running total so the last
                    // trading day brings it to the month's target to the cent.
                    reached++;
                    var next = decimal.Round(target.TargetInclVat * reached / trading.Count, 2);
                    dayTarget = next - cumulativeTarget;
                    cumulativeTarget = next;
                }
            }

            var actual = sales.GetValueOrDefault(date);
            cumulativeActual += actual;
            days.Add(new SalesTrackerDay(
                date,
                isTrading,
                dayTarget,
                actual,
                target is null ? null : cumulativeTarget,
                cumulativeActual,
                target is null ? null : cumulativeActual - cumulativeTarget,
                target is null ? null : Percent(cumulativeActual, cumulativeTarget)));
        }

        var elapsed = trading.Count(date => date <= day);
        var remaining = trading.Count - elapsed;
        var today = days[^1];
        var remainingTarget = target is null ? (decimal?)null : Math.Max(0m, target.TargetInclVat - cumulativeActual);

        return new SalesTrackerOutlet(
            business,
            code,
            label,
            target is not null,
            null,
            target?.TargetExclVat,
            target?.TargetInclVat,
            target?.TargetDays,
            target is null ? null : decimal.Round(target.TargetInclVat / target.TargetDays, 2),
            trading.Count,
            elapsed,
            remaining,
            Figures(today.Target, today.Actual),
            Figures(today.CumulativeTarget, cumulativeActual),
            target is null ? null : Percent(cumulativeActual, target.TargetInclVat),
            remainingTarget,
            remainingTarget is { } left && remaining > 0 ? decimal.Round(left / remaining, 2) : null,
            elapsed > 0 ? decimal.Round(cumulativeActual / elapsed * trading.Count, 2) : null,
            days);
    }

    /// <summary>Outlets added up. The target is theirs; the days are the calendar's.</summary>
    private static SalesTrackerOutlet Total(
        string business, string label, DateTime month, DateTime day, List<DateTime> dates, List<SalesTrackerOutlet> outlets)
    {
        var daysInMonth = SalesTrackerCalendar.DaysIn(month);
        var targeted = outlets.Where(outlet => outlet.HasTarget).ToList();
        var hasTarget = targeted.Count > 0;
        var targetInclVat = hasTarget ? targeted.Sum(outlet => outlet.TargetInclVat!.Value) : (decimal?)null;
        var targetExclVat = hasTarget ? targeted.Sum(outlet => outlet.TargetExclVat!.Value) : (decimal?)null;

        var days = new List<SalesTrackerDay>();
        for (var index = 0; index < dates.Count; index++)
        {
            var actual = outlets.Sum(outlet => outlet.Days[index].Actual);
            var cumulativeActual = outlets.Sum(outlet => outlet.Days[index].CumulativeActual);
            decimal? target = hasTarget ? targeted.Sum(outlet => outlet.Days[index].Target ?? 0m) : null;
            decimal? cumulativeTarget = hasTarget ? targeted.Sum(outlet => outlet.Days[index].CumulativeTarget ?? 0m) : null;
            days.Add(new SalesTrackerDay(
                dates[index],
                true,
                target,
                actual,
                cumulativeTarget,
                cumulativeActual,
                cumulativeTarget is { } owed ? cumulativeActual - owed : null,
                cumulativeTarget is { } basis ? Percent(cumulativeActual, basis) : null));
        }

        var today = days[^1];
        var remaining = daysInMonth - day.Day;
        var remainingTarget = targetInclVat is { } whole ? Math.Max(0m, whole - today.CumulativeActual) : (decimal?)null;
        var projections = outlets.Where(outlet => outlet.ProjectedMonth is not null).ToList();

        return new SalesTrackerOutlet(
            business,
            string.Empty,
            label,
            hasTarget,
            null,
            targetExclVat,
            targetInclVat,
            hasTarget ? daysInMonth : null,
            targetInclVat is { } monthly ? decimal.Round(monthly / daysInMonth, 2) : null,
            daysInMonth,
            day.Day,
            remaining,
            Figures(today.Target, today.Actual),
            Figures(today.CumulativeTarget, today.CumulativeActual),
            targetInclVat is { } all ? Percent(today.CumulativeActual, all) : null,
            remainingTarget,
            remainingTarget is { } left && remaining > 0 ? decimal.Round(left / remaining, 2) : null,
            projections.Count > 0 ? projections.Sum(outlet => outlet.ProjectedMonth!.Value) : null,
            days);
    }

    private static List<SalesTrackerOutlet> WithContribution(List<SalesTrackerOutlet> outlets, decimal? businessTarget) =>
        outlets.Select(outlet => outlet with { ContributionPercent = Share(outlet.TargetInclVat, businessTarget) }).ToList();

    // ── Vending productivity ────────────────────────────────────────────────────────────────

    private static List<SalesTrackerVendingProductivity> Productivity(
        DateTime day, List<SalesTrackerOutlet> vending, SalesTrackerOutlet vendingTotal, SalesTrackerFacts facts, List<SalesTrackerTakingsFact> dollars)
    {
        var mine = dollars.Where(fact => fact.Business == SaleBusinesses.Vending).ToList();

        // One row per vendor per day, a settlement that nets to nothing left out.
        var vendorDays = mine
            .GroupBy(fact => (fact.Outlet, Vendor: fact.Vendor ?? string.Empty, Date: fact.Date.Date))
            .Select(group => (group.Key.Outlet, group.Key.Vendor, group.Key.Date, Total: group.Sum(fact => fact.Total),
                Name: group.Select(fact => fact.VendorName).LastOrDefault(name => !string.IsNullOrWhiteSpace(name))))
            .Where(row => row.Total != 0m)
            .ToList();

        var rows = vending
            .Select(outlet =>
            {
                var own = vendorDays.Where(row => row.Outlet == outlet.Code).ToList();
                var onDay = own.Where(row => row.Date == day).ToList();
                var vendorDayCount = own.Count;
                var daysTraded = own.Select(row => row.Date).Distinct().Count();

                var vendors = own
                    .GroupBy(row => row.Vendor, StringComparer.Ordinal)
                    .Select(group =>
                    {
                        var total = group.Sum(row => row.Total);
                        var traded = group.Select(row => row.Date).Distinct().Count();
                        return new SalesTrackerVendor(
                            group.Key,
                            VendorName(group.Key, group.Select(row => row.Name).LastOrDefault(name => name is not null), facts),
                            traded,
                            total,
                            decimal.Round(total / traded, 2),
                            group.Where(row => row.Date == day).Sum(row => row.Total));
                    })
                    .OrderByDescending(vendor => vendor.MonthToDate)
                    .ThenBy(vendor => vendor.Code, StringComparer.Ordinal)
                    .ToList();

                return Productivity(
                    outlet.Code,
                    outlet.Label,
                    facts.ActiveVendors.GetValueOrDefault(outlet.Code),
                    onDay.Count,
                    outlet.Day,
                    vendorDayCount,
                    daysTraded,
                    vendorDayCount > 0 ? (decimal)vendorDayCount / daysTraded : null,
                    outlet,
                    vendors);
            })
            .ToList();

        if (rows.Count > 1)
        {
            var vendorDayCount = rows.Sum(row => row.VendorDaysToDate);
            var daysTraded = vendorDays.Select(row => row.Date).Distinct().Count();
            rows.Add(Productivity(
                string.Empty,
                AllVendingLabel,
                rows.Sum(row => row.ActiveVendors),
                rows.Sum(row => row.VendorsOnDay),
                vendingTotal.Day,
                vendorDayCount,
                daysTraded,
                daysTraded > 0 ? (decimal)vendorDayCount / daysTraded : null,
                vendingTotal,
                []));
        }

        return rows;
    }

    private static SalesTrackerVendingProductivity Productivity(
        string code, string label, int activeVendors, int vendorsOnDay, SalesTrackerFigures dayFigures,
        int vendorDays, int daysTraded, decimal? averageVendors, SalesTrackerOutlet outlet, List<SalesTrackerVendor> vendors) =>
        new(
            code,
            label,
            activeVendors,
            vendorsOnDay,
            dayFigures.Actual,
            vendorsOnDay > 0 ? decimal.Round(dayFigures.Actual / vendorsOnDay, 2) : null,
            vendorsOnDay > 0 && dayFigures.Target is > 0 ? decimal.Round(dayFigures.Target.Value / vendorsOnDay, 2) : null,
            vendorDays,
            daysTraded,
            averageVendors is { } shown ? decimal.Round(shown, 1) : null,
            outlet.MonthToDate.Actual,
            vendorDays > 0 ? decimal.Round(outlet.MonthToDate.Actual / vendorDays, 2) : null,
            averageVendors is > 0 && outlet.DailyTarget is { } daily ? decimal.Round(daily / averageVendors.Value, 2) : null,
            averageVendors is > 0 && outlet.RequiredPerTradingDay is { } needed ? decimal.Round(needed / averageVendors.Value, 2) : null,
            vendors);

    // ── Followed products ───────────────────────────────────────────────────────────────────

    private static SalesTrackerProductLines ProductLines(DateTime day, DateTime month, List<SalesTrackerOutlet> outlets, SalesTrackerFacts facts)
    {
        var followed = facts.Products.Select(product => product.ItemCode).ToHashSet(StringComparer.Ordinal);
        var lines = facts.Lines.Where(line => line.Date.Date >= month && line.Date.Date <= day && followed.Contains(line.ItemCode)).ToList();
        var places = outlets.Select(outlet => (outlet.Business, outlet.Code, outlet.Label)).ToList();
        foreach (var extra in lines
                     .Select(line => (line.Business, Code: line.Outlet))
                     .Distinct()
                     .Where(key => !places.Any(place => place.Business == key.Business && place.Code == key.Code))
                     .OrderBy(key => key.Business, StringComparer.Ordinal)
                     .ThenBy(key => key.Code, StringComparer.Ordinal)
                     .ToList())
        {
            places.Add((extra.Business, extra.Code, Name(extra.Business, extra.Code, facts)));
        }

        var rows = places
            .Select(place =>
            {
                var own = lines.Where(line => line.Business == place.Business && line.Outlet == place.Code).ToList();
                return ProductOutlet(place.Business, place.Code, place.Label, own, day, facts.Products);
            })
            .ToList();

        return new SalesTrackerProductLines(
            facts.ProductLinesName,
            facts.Products.ToList(),
            rows,
            ProductOutlet(TotalBusiness, string.Empty, GrandTotalLabel, lines, day, facts.Products));
    }

    private static SalesTrackerProductOutlet ProductOutlet(
        string business, string code, string label, List<SalesTrackerLineFact> lines, DateTime day, IReadOnlyList<SalesTrackerProduct> products)
    {
        var cells = products
            .Select(product =>
            {
                var own = lines.Where(line => line.ItemCode == product.ItemCode).ToList();
                return new SalesTrackerProductCell(
                    product.ItemCode,
                    own.Where(line => line.Date.Date == day).Sum(line => line.Quantity),
                    own.Sum(line => line.Quantity),
                    decimal.Round(own.Where(line => IsDollars(line.Currency)).Sum(line => line.NetValue), 2));
            })
            .ToList();

        return new SalesTrackerProductOutlet(
            business, code, label, cells,
            cells.Sum(cell => cell.DayUnits), cells.Sum(cell => cell.MonthUnits), cells.Sum(cell => cell.MonthValueExclVat));
    }

    // ── Top products ────────────────────────────────────────────────────────────────────────

    /// <summary>Every shop together, each shop, every vending centre together, then each centre.</summary>
    private static SalesTrackerTopProducts TopProducts(
        DateTime day, DateTime month, List<SalesTrackerOutlet> shops, List<SalesTrackerOutlet> vending, SalesTrackerFacts facts)
    {
        var lines = facts.Lines.Where(line => line.Date.Date >= month && line.Date.Date <= day).ToList();
        var rankings = new List<SalesTrackerProductRanking>();
        foreach (var (business, label, outlets) in new[] { (SaleBusinesses.Shops, AllShopsLabel, shops), (SaleBusinesses.Vending, AllVendingLabel, vending) })
        {
            var mine = lines.Where(line => line.Business == business).ToList();
            rankings.Add(Ranking(business, string.Empty, label, mine, day, facts));
            rankings.AddRange(outlets.Select(outlet =>
                Ranking(business, outlet.Code, outlet.Label, mine.Where(line => line.Outlet == outlet.Code).ToList(), day, facts)));
        }

        return new SalesTrackerTopProducts(TopProductsSize, rankings);
    }

    /// <summary>
    /// The best sellers by dollar sales before VAT over the month so far, then by units. Units count a sale
    /// in any currency, as the Shamiso flavours do; the money is dollars only.
    /// </summary>
    private static SalesTrackerProductRanking Ranking(
        string business, string code, string label, List<SalesTrackerLineFact> lines, DateTime day, SalesTrackerFacts facts)
    {
        var products = lines
            .GroupBy(line => line.ItemCode, StringComparer.Ordinal)
            .Select(group => (
                ItemCode: group.Key,
                DayUnits: group.Where(line => line.Date.Date == day).Sum(line => line.Quantity),
                DayValue: decimal.Round(group.Where(line => line.Date.Date == day && IsDollars(line.Currency)).Sum(line => line.NetValue), 2),
                MonthUnits: group.Sum(line => line.Quantity),
                MonthValue: decimal.Round(group.Where(line => IsDollars(line.Currency)).Sum(line => line.NetValue), 2)))
            .Where(product => product.MonthUnits != 0m || product.MonthValue != 0m)
            .OrderByDescending(product => product.MonthValue)
            .ThenByDescending(product => product.MonthUnits)
            .ThenBy(product => product.ItemCode, StringComparer.Ordinal)
            .ToList();

        var monthValue = products.Sum(product => product.MonthValue);
        var best = products
            .Take(TopProductsSize)
            .Select((product, index) => new SalesTrackerRankedProduct(
                index + 1, product.ItemCode, ItemName(product.ItemCode, facts),
                product.DayUnits, product.DayValue, product.MonthUnits, product.MonthValue,
                Percent(product.MonthValue, monthValue)))
            .ToList();

        return new SalesTrackerProductRanking(
            business, code, label, best, products.Count,
            products.Sum(product => product.DayUnits), products.Sum(product => product.DayValue),
            products.Sum(product => product.MonthUnits), monthValue);
    }

    private static string ItemName(string code, SalesTrackerFacts facts) =>
        facts.ItemNames is { } names && names.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : code;

    // ── Other currencies ────────────────────────────────────────────────────────────────────

    private static List<SalesTrackerCurrencyAmount> OtherCurrencies(
        DateTime month, DateTime day, List<SalesTrackerOutlet> outlets, SalesTrackerFacts facts) =>
        facts.Takings
            .Where(fact => !IsDollars(fact.Currency) && fact.Date.Date >= month && fact.Date.Date <= day)
            .GroupBy(fact => (fact.Business, fact.Outlet, Currency: fact.Currency!.Trim().ToUpperInvariant()))
            .Select(group => new SalesTrackerCurrencyAmount(
                outlets.FirstOrDefault(outlet => outlet.Business == group.Key.Business && outlet.Code == group.Key.Outlet)?.Label
                    ?? Name(group.Key.Business, group.Key.Outlet, facts),
                group.Key.Currency,
                group.Sum(fact => fact.Total)))
            .Where(amount => amount.Amount != 0m)
            .OrderBy(amount => amount.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(amount => amount.Currency, StringComparer.Ordinal)
            .ToList();

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private static SalesTrackerFigures Figures(decimal? target, decimal actual) =>
        new(target, actual, target is null ? null : actual - target.Value, target is { } basis ? Percent(actual, basis) : null);

    /// <summary>One decimal place; null when there is nothing to measure against.</summary>
    internal static decimal? Percent(decimal actual, decimal target) =>
        target > 0 ? decimal.Round(actual / target * 100m, 1) : null;

    private static decimal? Share(decimal? part, decimal? whole) =>
        part is { } value && whole is > 0 ? decimal.Round(value / whole.Value * 100m, 2) : null;

    private static string Name(string business, string code, SalesTrackerFacts facts)
    {
        if (code.Length == 0)
        {
            return business == SaleBusinesses.Vending ? "No business partner" : "No warehouse";
        }

        var names = business == SaleBusinesses.Vending ? facts.PartnerNames : facts.ShopNames;
        return names.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : code;
    }

    private static string VendorName(string code, string? fromSales, SalesTrackerFacts facts)
    {
        if (code.Length == 0)
        {
            return "No vendor recorded";
        }

        return facts.VendorNames.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim()
            : !string.IsNullOrWhiteSpace(fromSales) ? fromSales.Trim()
            : code;
    }

    /// <summary>A sale with no currency recorded is dollars, as every other sales report reads it.</summary>
    internal static bool IsDollars(string? currency) =>
        string.IsNullOrWhiteSpace(currency) || string.Equals(currency.Trim(), "USD", StringComparison.OrdinalIgnoreCase);
}
