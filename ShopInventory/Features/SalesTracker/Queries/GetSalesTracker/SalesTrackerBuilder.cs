using ShopInventory.Common.Sales;
using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;

namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>A month's target for one outlet, as saved, and a vending centre's count of vendors.</summary>
internal sealed record SalesTrackerTargetFact(
    string Business, string Code, string Label, decimal TargetExclVat, decimal TargetInclVat, int TargetDays, int SortOrder, int? Vendors = null);

/// <summary>A month's units target for one followed product at one shop.</summary>
/// <param name="Outlet">The shop's warehouse, upper-cased.</param>
/// <param name="ItemCode">The product, upper-cased.</param>
/// <param name="Units">The month's units.</param>
internal sealed record SalesTrackerUnitsTargetFact(string Outlet, string ItemCode, decimal Units);

/// <summary>One outlet's takings on one day from one vendor in one currency.</summary>
/// <param name="Outlet">A shop's warehouse or a vending sale's business partner, trimmed and upper-cased.</param>
/// <param name="Vendor">The vending vendor's code, upper-cased; null on a shop sale.</param>
/// <param name="Date">The sale day.</param>
/// <param name="Business">"shops" or "vending".</param>
/// <param name="VendorName">The vendor's name as the sale recorded it.</param>
/// <param name="Currency">The sale's currency; dollars when blank.</param>
/// <param name="Total">The sales' total with VAT.</param>
/// <param name="Invoices">How many sales — invoices — the total is of.</param>
internal sealed record SalesTrackerTakingsFact(
    DateTime Date, string Business, string Outlet, string? Vendor, string? VendorName, string? Currency, decimal Total, int Invoices = 1);

/// <summary>An active vendor on file under a vending centre.</summary>
/// <param name="Outlet">The centre's business partner, upper-cased.</param>
/// <param name="Code">The vendor's route customer code, upper-cased.</param>
/// <param name="Name">The vendor's name.</param>
internal sealed record SalesTrackerVendorOnFile(string Outlet, string Code, string Name);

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
/// <param name="VendorsOnFile">Every active vendor on file, so one who has not sold is listed too.</param>
/// <param name="UnitsTargets">The month's units targets for the followed products, by shop and product.</param>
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
    IReadOnlyDictionary<string, string>? ItemNames = null,
    IReadOnlyList<SalesTrackerVendorOnFile>? VendorsOnFile = null,
    IReadOnlyList<SalesTrackerUnitsTargetFact>? UnitsTargets = null);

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

    /// <summary>The part of the units a ranking's best sellers sell between them.</summary>
    public const decimal TopProductsCoverPercent = 80m;

    /// <summary>The days a week a vendor is expected to sell on; the other two are off.</summary>
    public const int VendorWorkingDaysPerWeek = 5;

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
        var productLines = ProductLines(day, month, dates, [.. shops, .. vending], facts);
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
        var targetDays = VendorTargetDays(day);
        var onFile = facts.VendorsOnFile ?? [];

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
                var invoices = mine.Where(fact => fact.Outlet == outlet.Code).ToList();
                var onDay = own.Where(row => row.Date == day).ToList();
                var vendorDayCount = own.Count;
                var daysTraded = own.Select(row => row.Date).Distinct().Count();

                var sold = own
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
                    .ToList();

                // A vendor on file who has not sold this month is as absent as can be: listed, with no days.
                var idle = onFile
                    .Where(vendor => vendor.Outlet == outlet.Code && !sold.Any(seller => seller.Code == vendor.Code))
                    .GroupBy(vendor => vendor.Code, StringComparer.Ordinal)
                    .Select(group => new SalesTrackerVendor(group.Key, VendorName(group.Key, group.First().Name, facts), 0, 0m, 0m, 0m));

                var vendors = sold.Concat(idle)
                    .OrderByDescending(vendor => vendor.MonthToDate)
                    .ThenByDescending(vendor => vendor.DaysTraded)
                    .ThenBy(vendor => vendor.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(vendor => vendor.Code, StringComparer.Ordinal)
                    .ToList();

                var days = VendingDays(outlet.Days, own.Select(row => row.Date).ToList(), invoices);
                var counted = facts.Targets.FirstOrDefault(target => target.Business == SaleBusinesses.Vending && target.Code == outlet.Code)?.Vendors;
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
                    vendors,
                    targetDays,
                    days,
                    counted is > 0 ? counted : null);
            })
            .ToList();

        if (rows.Count > 1)
        {
            var vendorDayCount = rows.Sum(row => row.VendorDaysToDate);
            var daysTraded = vendorDays.Select(row => row.Date).Distinct().Count();
            var days = VendingDays(vendingTotal.Days, vendorDays.Select(row => row.Date).ToList(), mine);
            var targeted = rows.Where(row => vending.Any(outlet => outlet.Code == row.Code && outlet.HasTarget)).ToList();
            var counted = targeted.Count > 0 && targeted.All(row => row.VendorCount is not null) ? targeted.Sum(row => row.VendorCount!.Value) : (int?)null;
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
                [],
                targetDays,
                days,
                counted));
        }

        return rows;
    }

    /// <summary>Five of every seven days of the month to <paramref name="day"/>, rounded down.</summary>
    internal static int VendorTargetDays(DateTime day) => day.Day * VendorWorkingDaysPerWeek / 7;

    /// <summary>Each day's selling vendors, invoices and sales, and the vendor's average day to the end of it.</summary>
    private static List<SalesTrackerVendingDay> VendingDays(
        List<SalesTrackerDay> outletDays, List<DateTime> vendorDates, List<SalesTrackerTakingsFact> invoices)
    {
        var vendorsBy = vendorDates.GroupBy(date => date).ToDictionary(group => group.Key, group => group.Count());
        var invoicesBy = invoices.GroupBy(fact => fact.Date.Date).ToDictionary(group => group.Key, group => group.Sum(fact => fact.Invoices));
        var result = new List<SalesTrackerVendingDay>();
        var vendorDays = 0;
        foreach (var outletDay in outletDays)
        {
            var vendors = vendorsBy.GetValueOrDefault(outletDay.Date);
            vendorDays += vendors;
            result.Add(new SalesTrackerVendingDay(
                outletDay.Date,
                vendors,
                invoicesBy.GetValueOrDefault(outletDay.Date),
                outletDay.Actual,
                vendors > 0 ? decimal.Round(outletDay.Actual / vendors, 2) : null,
                vendorDays,
                outletDay.CumulativeActual,
                vendorDays > 0 ? decimal.Round(outletDay.CumulativeActual / vendorDays, 2) : null));
        }

        return result;
    }

    private static SalesTrackerVendingProductivity Productivity(
        string code, string label, int activeVendors, int vendorsOnDay, SalesTrackerFigures dayFigures,
        int vendorDays, int daysTraded, decimal? averageVendors, SalesTrackerOutlet outlet, List<SalesTrackerVendor> vendors,
        int targetDays, List<SalesTrackerVendingDay> days, int? vendorCount)
    {
        // With the vendors counted, every vendor's month is the same share of the target, sold over the
        // five days in seven a vendor works; without them, the daily target over the vendors a day.
        decimal? perVendorMonth = vendorCount is > 0 && outlet.TargetInclVat is { } month ? decimal.Round(month / vendorCount.Value, 2) : null;
        var workingDays = outlet.TradingDaysInMonth * (decimal)VendorWorkingDaysPerWeek / 7m;
        var workingDaysLeft = outlet.TradingDaysRemaining * (decimal)VendorWorkingDaysPerWeek / 7m;
        var targetPerVendorDay = perVendorMonth is not null
            ? decimal.Round(outlet.TargetInclVat!.Value / vendorCount!.Value / workingDays, 2)
            : averageVendors is > 0 && outlet.DailyTarget is { } daily ? decimal.Round(daily / averageVendors.Value, 2) : (decimal?)null;
        var neededPerVendorDay = perVendorMonth is not null
            ? outlet.RemainingTarget is { } left && workingDaysLeft > 0 ? decimal.Round(left / vendorCount!.Value / workingDaysLeft, 2) : null
            : averageVendors is > 0 && outlet.RequiredPerTradingDay is { } needed ? decimal.Round(needed / averageVendors.Value, 2) : (decimal?)null;

        return new(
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
            targetPerVendorDay,
            neededPerVendorDay,
            vendors,
            outlet.ContributionPercent,
            days.Count > 0 ? days[^1].Invoices : 0,
            days.Sum(entry => entry.Invoices),
            targetDays,
            days,
            vendorCount,
            perVendorMonth,
            targetPerVendorDay is { } perDay ? decimal.Round(perDay * targetDays, 2) : null);
    }

    // ── Followed products ───────────────────────────────────────────────────────────────────

    private static SalesTrackerProductLines ProductLines(
        DateTime day, DateTime month, List<DateTime> dates, List<SalesTrackerOutlet> outlets, SalesTrackerFacts facts)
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

        // Units targets are the shops'; a vending centre has none.
        var daysInMonth = SalesTrackerCalendar.DaysIn(month);
        var targets = (facts.UnitsTargets ?? [])
            .Where(target => target.Units > 0m && followed.Contains(target.ItemCode))
            .ToList();
        IReadOnlyList<SalesTrackerUnitsTargetFact> TargetsAt(string business, string code) =>
            business == SaleBusinesses.Shops ? targets.Where(target => target.Outlet == code).ToList() : [];

        var rows = places
            .Select(place =>
            {
                var own = lines.Where(line => line.Business == place.Business && line.Outlet == place.Code).ToList();
                return ProductOutlet(place.Business, place.Code, place.Label, own, day, facts.Products, TargetsAt(place.Business, place.Code), daysInMonth);
            })
            .ToList();

        var shopLines = lines.Where(line => line.Business == SaleBusinesses.Shops).ToList();
        var shopsTotal = ProductOutlet(SaleBusinesses.Shops, string.Empty, ShopsTotalLabel, shopLines, day, facts.Products, targets, daysInMonth);
        return new SalesTrackerProductLines(
            facts.ProductLinesName,
            facts.Products.ToList(),
            rows,
            ProductOutlet(TotalBusiness, string.Empty, GrandTotalLabel, lines, day, facts.Products, targets, daysInMonth),
            shopsTotal,
            shopsTotal.MonthTarget,
            UnitsDays(dates, daysInMonth, shopLines, targets));
    }

    /// <summary>A month's units target to <paramref name="day"/>: spread evenly over the month's days, in whole units.</summary>
    internal static decimal UnitsTargetTo(decimal units, int day, int daysInMonth) =>
        decimal.Round(units * day / daysInMonth, 0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The shops' units each day against every shop's and product's target spread evenly over the month's
    /// days, each in whole units, so the month's last day brings the total to the targets added up.
    /// </summary>
    private static List<SalesTrackerUnitsDay> UnitsDays(
        List<DateTime> dates, int daysInMonth, List<SalesTrackerLineFact> lines, List<SalesTrackerUnitsTargetFact> targets)
    {
        var units = lines.GroupBy(line => line.Date.Date).ToDictionary(group => group.Key, group => group.Sum(line => line.Quantity));
        var result = new List<SalesTrackerUnitsDay>();
        var cumulativeTarget = 0m;
        var cumulativeUnits = 0m;
        foreach (var date in dates)
        {
            decimal? dayTarget = null;
            if (targets.Count > 0)
            {
                var next = targets.Sum(target => UnitsTargetTo(target.Units, date.Day, daysInMonth));
                dayTarget = next - cumulativeTarget;
                cumulativeTarget = next;
            }

            var sold = units.GetValueOrDefault(date);
            cumulativeUnits += sold;
            result.Add(new SalesTrackerUnitsDay(date, dayTarget, sold, targets.Count == 0 ? null : cumulativeTarget, cumulativeUnits));
        }

        return result;
    }

    private static SalesTrackerProductOutlet ProductOutlet(
        string business, string code, string label, List<SalesTrackerLineFact> lines, DateTime day, IReadOnlyList<SalesTrackerProduct> products,
        IReadOnlyList<SalesTrackerUnitsTargetFact> targets, int daysInMonth)
    {
        var cells = products
            .Select(product =>
            {
                var own = lines.Where(line => line.ItemCode == product.ItemCode).ToList();
                var mine = targets.Where(target => target.ItemCode == product.ItemCode).ToList();
                return new SalesTrackerProductCell(
                    product.ItemCode,
                    own.Where(line => line.Date.Date == day).Sum(line => line.Quantity),
                    own.Sum(line => line.Quantity),
                    decimal.Round(own.Where(line => IsDollars(line.Currency)).Sum(line => line.NetValue), 2),
                    mine.Count > 0 ? mine.Sum(target => target.Units) : null,
                    mine.Count > 0 ? mine.Sum(target => UnitsTargetTo(target.Units, day.Day, daysInMonth)) : null);
            })
            .ToList();

        var targeted = cells.Where(cell => cell.MonthTarget is not null).ToList();
        return new SalesTrackerProductOutlet(
            business, code, label, cells,
            cells.Sum(cell => cell.DayUnits), cells.Sum(cell => cell.MonthUnits), cells.Sum(cell => cell.MonthValueExclVat),
            targeted.Count > 0 ? targeted.Sum(cell => cell.MonthTarget!.Value) : null,
            targeted.Count > 0 ? targeted.Sum(cell => cell.TargetToDate!.Value) : null);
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

        return new SalesTrackerTopProducts(TopProductsCoverPercent, rankings);
    }

    /// <summary>
    /// The best sellers by units over the month so far, then by dollar sales before VAT: as many as sell
    /// four in five of the units between them, the one that takes them past it included. Units count a sale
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
            .OrderByDescending(product => product.MonthUnits)
            .ThenByDescending(product => product.MonthValue)
            .ThenBy(product => product.ItemCode, StringComparer.Ordinal)
            .ToList();

        var monthUnits = products.Sum(product => product.MonthUnits);
        var cover = monthUnits * TopProductsCoverPercent / 100m;
        var best = new List<SalesTrackerRankedProduct>();
        var running = 0m;
        foreach (var product in products)
        {
            if (monthUnits <= 0m || product.MonthUnits <= 0m || running >= cover)
            {
                break;
            }

            running += product.MonthUnits;
            best.Add(new SalesTrackerRankedProduct(
                best.Count + 1, product.ItemCode, ItemName(product.ItemCode, facts),
                product.DayUnits, product.DayValue, product.MonthUnits, product.MonthValue,
                Percent(product.MonthUnits, monthUnits), Percent(running, monthUnits)));
        }

        return new SalesTrackerProductRanking(
            business, code, label, best, products.Count,
            products.Sum(product => product.DayUnits), products.Sum(product => product.DayValue),
            monthUnits, products.Sum(product => product.MonthValue));
    }

    private static string ItemName(string code, SalesTrackerFacts facts) =>
        facts.ItemNames is { } names && names.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : code;

    // ── Other currencies ────────────────────────────────────────────────────────────────────

    private static List<SalesTrackerCurrencyAmount> OtherCurrencies(
        DateTime month, DateTime day, List<SalesTrackerOutlet> outlets, SalesTrackerFacts facts) =>
        facts.Takings
            .Where(fact => !IsDollars(fact.Currency) && fact.Date.Date >= month && fact.Date.Date <= day)
            .GroupBy(fact => (fact.Business, fact.Outlet, Currency: ManagementSalesRollup.CurrencyKey(fact.Currency)))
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
