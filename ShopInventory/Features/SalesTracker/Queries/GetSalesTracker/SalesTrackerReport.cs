namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>
/// Every shop and vending centre against its month's target: one day, the month to date, and every day
/// of the month so far with the running totals.
/// </summary>
/// <remarks><list type="table">
/// <item><term>Money</term><description>US dollars, VAT included, as the tills rang the sales up and before any credit note — the basis management's "Target Incl. VAT" is set on. Takings in any other currency are in none of the figures and are listed in <c>OtherCurrencies</c>.</description></item>
/// <item><term>Shops / Vending</term><description>Each outlet with a target for the month, in the order the targets list them, then any other outlet that sold in the month with no target.</description></item>
/// <item><term>ShopsTotal / VendingTotal / GrandTotal</term><description>Every outlet added up, those without a target included in the sales.</description></item>
/// <item><term>Productivity</term><description>One row per vending centre, then all vending: the vendors who sold, their invoices, and what each vendor sold on average, on the day, each day and to date.</description></item>
/// <item><term>ProductLines</term><description>The new Shamiso flavours, units per outlet, and the shops' units each day against the month's units target.</description></item>
/// <item><term>TopProducts</term><description>The products that sell 80% of the units: all shops, each shop, all vending, each centre.</description></item>
/// <item><term>IsFinal</term><description>True when <c>AsOf</c> is the month's last day: the month's final figures.</description></item>
/// </list></remarks>
public sealed record SalesTrackerReport(
    DateTime Month,
    DateTime AsOf,
    int DaysInMonth,
    bool IsFinal,
    bool HasTargets,
    List<SalesTrackerOutlet> Shops,
    List<SalesTrackerOutlet> Vending,
    SalesTrackerOutlet ShopsTotal,
    SalesTrackerOutlet VendingTotal,
    SalesTrackerOutlet GrandTotal,
    List<SalesTrackerVendingProductivity> Productivity,
    SalesTrackerProductLines ProductLines,
    List<SalesTrackerCurrencyAmount> OtherCurrencies,
    SalesTrackerTopProducts TopProducts,
    DateTime GeneratedAtUtc);

/// <summary>One shop, one vending centre, or a total of them.</summary>
/// <remarks><list type="table">
/// <item><term>Business</term><description><c>shops</c>, <c>vending</c> or <c>total</c>.</description></item>
/// <item><term>Code</term><description>A shop's warehouse or a vending centre's business partner; empty on a total.</description></item>
/// <item><term>ContributionPercent</term><description>The outlet's share of its line of business's target; a line of business's share of the grand total. Null without a target.</description></item>
/// <item><term>DailyTarget</term><description>The month's target with VAT over <c>TargetDays</c>, as management states it. On a total, over the days in the month.</description></item>
/// <item><term>TradingDaysInMonth</term><description>The days the target is spread over; see <c>SalesTrackerCalendar</c>. Calendar days on a total or an outlet without a target.</description></item>
/// <item><term>Day</term><description>The <c>AsOf</c> day. Its target is nothing on a day the outlet is not expected to trade.</description></item>
/// <item><term>MonthToDate</term><description>The first of the month to <c>AsOf</c>, against the target of the trading days so far.</description></item>
/// <item><term>MonthAchievedPercent</term><description>Sales to date over the whole month's target.</description></item>
/// <item><term>RequiredPerTradingDay</term><description>What is still to sell over the trading days left; null when none are left.</description></item>
/// <item><term>ProjectedMonth</term><description>Sales to date over the trading days gone, times the month's trading days: where the month ends at this pace.</description></item>
/// <item><term>Days</term><description>Every day from the first to <c>AsOf</c>, with the running totals.</description></item>
/// </list></remarks>
public sealed record SalesTrackerOutlet(
    string Business,
    string Code,
    string Label,
    bool HasTarget,
    decimal? ContributionPercent,
    decimal? TargetExclVat,
    decimal? TargetInclVat,
    int? TargetDays,
    decimal? DailyTarget,
    int TradingDaysInMonth,
    int TradingDaysElapsed,
    int TradingDaysRemaining,
    SalesTrackerFigures Day,
    SalesTrackerFigures MonthToDate,
    decimal? MonthAchievedPercent,
    decimal? RemainingTarget,
    decimal? RequiredPerTradingDay,
    decimal? ProjectedMonth,
    List<SalesTrackerDay> Days);

/// <summary>Sales against target over a day or the month to date. Target-based figures are null without a target.</summary>
public sealed record SalesTrackerFigures(
    decimal? Target,
    decimal Actual,
    decimal? Variance,
    decimal? AchievedPercent);

/// <summary>One day of the month and the running totals to the end of it.</summary>
/// <param name="IsTradingDay">Whether the outlet is expected to trade; always true on an outlet without a target.</param>
/// <param name="Target">That day's share of the month's target; nothing on a day it does not trade.</param>
/// <param name="Actual">Dollar sales on the day, VAT included.</param>
/// <param name="CumulativeActual">Dollar sales from the first of the month to the end of the day.</param>
/// <param name="Date">The day.</param>
/// <param name="CumulativeTarget">The target from the first of the month to the end of the day.</param>
/// <param name="CumulativeVariance">Cumulative sales less the cumulative target.</param>
/// <param name="CumulativePercent">Cumulative sales as a percentage of the cumulative target.</param>
public sealed record SalesTrackerDay(
    DateTime Date,
    bool IsTradingDay,
    decimal? Target,
    decimal Actual,
    decimal? CumulativeTarget,
    decimal CumulativeActual,
    decimal? CumulativeVariance,
    decimal? CumulativePercent);

/// <summary>
/// One vending centre's vendors: how many sold and on how many invoices, and what each vendor sold on
/// average — on the day, each day and over the month so far — set against what each needs to sell for
/// the centre to make its target.
/// </summary>
/// <remarks><list type="table">
/// <item><term>ActiveVendors</term><description>Vendors on file under the centre and not deactivated.</description></item>
/// <item><term>VendorsOnDay</term><description>Vendors who sold, a dollar settlement, on the day.</description></item>
/// <item><term>RequiredPerVendorOnDay</term><description>The day's target over the vendors who sold.</description></item>
/// <item><term>VendorDaysToDate</term><description>Each day's selling vendors added up over the month so far.</description></item>
/// <item><term>AveragePerVendorDay</term><description>Sales to date over vendor-days: a vendor's average day.</description></item>
/// <item><term>TargetPerVendorDay</term><description>The daily target over the average vendors a day: the average day each vendor needs.</description></item>
/// <item><term>RequiredPerVendorDay</term><description>What is still to sell per trading day, over the average vendors a day: the average day each vendor needs from here.</description></item>
/// <item><term>Vendors</term><description>Every vendor on file and every vendor who sold this month, best month first.</description></item>
/// <item><term>ContributionPercent</term><description>The centre's part of the vending target, which management sets from each centre's part of the previous month's sales.</description></item>
/// <item><term>InvoicesOnDay</term><description>Dollar invoices on the day.</description></item>
/// <item><term>InvoicesToDate</term><description>Dollar invoices over the month so far.</description></item>
/// <item><term>VendorTargetDays</term><description>The days a vendor should have sold on by now: five of every seven days of the month so far, rounded down.</description></item>
/// <item><term>Days</term><description>Every day of the month so far, with its running totals.</description></item>
/// <item><term>VendorCount</term><description>The vendors management counts the centre as having; null when none is set.</description></item>
/// <item><term>TargetPerVendorMonth</term><description>The centre's target over its vendors: each vendor's month.</description></item>
/// <item><term>VendorTargetToDate</term><description>What a vendor should have sold by now: the target vendor-day over the target days.</description></item>
/// </list>
/// <para>With the vendors counted, <c>TargetPerVendorDay</c> is each vendor's month over the days a vendor works
/// in it, five of every seven; without them, the daily target over the vendors the centre averages a day.</para>
/// </remarks>
public sealed record SalesTrackerVendingProductivity(
    string Code,
    string Label,
    int ActiveVendors,
    int VendorsOnDay,
    decimal DaySales,
    decimal? AveragePerVendorOnDay,
    decimal? RequiredPerVendorOnDay,
    int VendorDaysToDate,
    int DaysTradedToDate,
    decimal? AverageVendorsPerDay,
    decimal MonthToDate,
    decimal? AveragePerVendorDay,
    decimal? TargetPerVendorDay,
    decimal? RequiredPerVendorDay,
    List<SalesTrackerVendor> Vendors,
    decimal? ContributionPercent,
    int InvoicesOnDay,
    int InvoicesToDate,
    int VendorTargetDays,
    List<SalesTrackerVendingDay> Days,
    int? VendorCount = null,
    decimal? TargetPerVendorMonth = null,
    decimal? VendorTargetToDate = null);

/// <summary>One vending centre's day, and its month to the end of it.</summary>
/// <param name="Date">The day.</param>
/// <param name="Vendors">Vendors who sold on the day.</param>
/// <param name="Invoices">Dollar invoices on the day.</param>
/// <param name="Sales">Dollar sales on the day, VAT included.</param>
/// <param name="AveragePerVendor">The day's sales over its vendors; null on a day no vendor sold.</param>
/// <param name="VendorDaysToDate">Vendors who sold, added up day by day to the end of this one.</param>
/// <param name="SalesToDate">Dollar sales from the first of the month to the end of the day.</param>
/// <param name="AverageToDate">Sales to date over vendor-days to date; null before any vendor sold.</param>
public sealed record SalesTrackerVendingDay(
    DateTime Date,
    int Vendors,
    int Invoices,
    decimal Sales,
    decimal? AveragePerVendor,
    int VendorDaysToDate,
    decimal SalesToDate,
    decimal? AverageToDate);

/// <summary>One vendor's month so far.</summary>
/// <param name="AveragePerDay">Sales over the days the vendor sold; nothing for a vendor who has not sold.</param>
/// <param name="Code">The vendor's route customer code.</param>
/// <param name="Name">The vendor's name.</param>
/// <param name="DaysTraded">Days in the month so far the vendor sold anything.</param>
/// <param name="MonthToDate">The vendor's dollar sales from the first of the month.</param>
/// <param name="DaySales">The vendor's dollar sales on the day.</param>
public sealed record SalesTrackerVendor(
    string Code,
    string Name,
    int DaysTraded,
    decimal MonthToDate,
    decimal AveragePerDay,
    decimal DaySales);

/// <summary>A followed set of products — the new Shamiso flavours — sold at each outlet.</summary>
/// <param name="Name">The heading the products are followed under.</param>
/// <param name="Products">The followed products, in order.</param>
/// <param name="Outlets">Every outlet that has a target or sold one of them.</param>
/// <param name="Total">Every outlet added up.</param>
/// <param name="ShopsTotal">The shops added up: what the units targets are measured against.</param>
/// <param name="MonthUnitsTarget">The month's units targets for the shops, every shop and product together; null when none is set.</param>
/// <param name="Days">The shops' units each day of the month so far, against each shop's and product's target spread evenly over the month's days.</param>
public sealed record SalesTrackerProductLines(
    string Name,
    List<SalesTrackerProduct> Products,
    List<SalesTrackerProductOutlet> Outlets,
    SalesTrackerProductOutlet Total,
    SalesTrackerProductOutlet ShopsTotal,
    decimal? MonthUnitsTarget,
    List<SalesTrackerUnitsDay> Days);

/// <summary>One day's units against the day's share of the month's units target, and the running totals.</summary>
/// <param name="Date">The day.</param>
/// <param name="Target">The day's share of the month's units target; null when none is set.</param>
/// <param name="Units">Units sold on the day.</param>
/// <param name="CumulativeTarget">The target from the first of the month to the end of the day.</param>
/// <param name="CumulativeUnits">Units sold from the first of the month to the end of the day.</param>
public sealed record SalesTrackerUnitsDay(
    DateTime Date,
    decimal? Target,
    decimal Units,
    decimal? CumulativeTarget,
    decimal CumulativeUnits);

public sealed record SalesTrackerProduct(string ItemCode, string Name);

/// <summary>One outlet's units of each product, on the day and over the month so far.</summary>
/// <param name="MonthValueExclVat">Dollar sales before VAT, over the month so far.</param>
/// <param name="Business">"shops", "vending" or "total".</param>
/// <param name="Code">The outlet's code.</param>
/// <param name="Label">The outlet's name.</param>
/// <param name="Cells">One cell per tracked product, in the products' order.</param>
/// <param name="DayUnits">Units of the tracked products sold on the day.</param>
/// <param name="MonthUnits">Units of the tracked products sold from the first of the month.</param>
/// <param name="MonthTarget">The month's units target, its products' added; null when none of them has one.</param>
/// <param name="TargetToDate">The target spread evenly over the month's days, to the day, in whole units.</param>
public sealed record SalesTrackerProductOutlet(
    string Business,
    string Code,
    string Label,
    List<SalesTrackerProductCell> Cells,
    decimal DayUnits,
    decimal MonthUnits,
    decimal MonthValueExclVat,
    decimal? MonthTarget = null,
    decimal? TargetToDate = null);

/// <summary>One product at one outlet, and its units target for the month and to date.</summary>
public sealed record SalesTrackerProductCell(
    string ItemCode,
    decimal DayUnits,
    decimal MonthUnits,
    decimal MonthValueExclVat,
    decimal? MonthTarget = null,
    decimal? TargetToDate = null);

/// <summary>
/// The products that sell four in five of the units over the month so far — the few that carry the
/// most — every shop together, then each shop, then every vending centre together and each centre.
/// </summary>
/// <param name="CoveragePercent">The part of the units each list's products sell between them: 80.</param>
/// <param name="Rankings">All shops, each shop, all vending, then each centre, in the tracker's order.</param>
public sealed record SalesTrackerTopProducts(decimal CoveragePercent, List<SalesTrackerProductRanking> Rankings);

/// <summary>One outlet's best sellers, or a whole line of business's.</summary>
/// <param name="Business">"shops" or "vending".</param>
/// <param name="Code">The outlet's code; empty for a whole line of business.</param>
/// <param name="Label">The outlet's name, or "All shops" and "All vending".</param>
/// <param name="Products">Best first by units, as many as sell <c>CoveragePercent</c> of the units between them.</param>
/// <param name="ProductCount">Every product sold, the best sellers among them.</param>
/// <param name="DayUnits">Units of every product sold on the day, in any currency.</param>
/// <param name="DayValueExclVat">Dollar sales of every product on the day, before VAT.</param>
/// <param name="MonthUnits">Units of every product sold from the first of the month, in any currency.</param>
/// <param name="MonthValueExclVat">Dollar sales of every product from the first of the month, before VAT.</param>
public sealed record SalesTrackerProductRanking(
    string Business,
    string Code,
    string Label,
    List<SalesTrackerRankedProduct> Products,
    int ProductCount,
    decimal DayUnits,
    decimal DayValueExclVat,
    decimal MonthUnits,
    decimal MonthValueExclVat);

/// <summary>One best seller: its units in any currency and its dollar sales before VAT.</summary>
/// <param name="Rank">1 for the best seller.</param>
/// <param name="ItemCode">The SAP item code.</param>
/// <param name="Name">The item's name, or its code when it has none.</param>
/// <param name="DayUnits">Units sold on the day.</param>
/// <param name="DayValueExclVat">Dollar sales on the day.</param>
/// <param name="MonthUnits">Units sold from the first of the month; what the ranking is by.</param>
/// <param name="MonthValueExclVat">Dollar sales from the first of the month.</param>
/// <param name="SharePercent">Its part of the list's units over the month; null when there are none.</param>
/// <param name="CumulativeSharePercent">Its part and every better seller's together.</param>
public sealed record SalesTrackerRankedProduct(
    int Rank,
    string ItemCode,
    string Name,
    decimal DayUnits,
    decimal DayValueExclVat,
    decimal MonthUnits,
    decimal MonthValueExclVat,
    decimal? SharePercent,
    decimal? CumulativeSharePercent);

/// <summary>An outlet's takings in a currency other than dollars over the month so far, in none of the figures.</summary>
public sealed record SalesTrackerCurrencyAmount(string Label, string Currency, decimal Amount);
