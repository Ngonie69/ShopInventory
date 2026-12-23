// Mirrors ShopInventory/Features/SalesTracker: the tracker report, the targets, the email schedule and a send's result.
// Nullability matches the API exactly.

using System.Globalization;

namespace ShopInventory.Web.Features.SalesTracker;

/// <summary>Where the sales tracker lives on the API, and the two cadences its emails come in.</summary>
public static class SalesTrackerApi
{
    public const string Base = "api/sales-tracker";

    /// <summary>The month to today, so far, sent every day at 17:30.</summary>
    public const string Daily = "daily";

    /// <summary>The month just ended, final, sent on the 1st.</summary>
    public const string Monthly = "monthly";

    public static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The day a tracker of <paramref name="cadence"/> runs to, as the API works it out: the day asked for a
    /// daily one; for a monthly one the asked day's month end, but never past yesterday.
    /// </summary>
    public static DateTime AsOf(string cadence, DateTime asked, DateTime todayCat)
    {
        if (cadence != Monthly)
        {
            return asked.Date;
        }

        var last = new DateTime(asked.Year, asked.Month, 1).AddMonths(1).AddDays(-1);
        var yesterday = todayCat.Date.AddDays(-1);
        return last <= yesterday ? last : yesterday;
    }
}

/// <summary>A month's shop and vending targets, with every outlet that could be given one.</summary>
public sealed class CounterMonthTargets
{
    public DateTime Month { get; set; }
    public int DaysInMonth { get; set; }

    /// <summary>The VAT rate a before-VAT figure is worked out at when none is given, e.g. 0.155.</summary>
    public decimal VatRate { get; set; }

    public List<CounterMonthTargetRow> Outlets { get; set; } = [];

    /// <summary>The month's units targets for the new Shamiso flavours, by shop and flavour.</summary>
    public ProductLineTargets ProductLine { get; set; } = new();
}

/// <summary>The month's units targets for the followed products, one per shop per product.</summary>
public sealed class ProductLineTargets
{
    public string Name { get; set; } = string.Empty;
    public List<SalesTrackerProduct> Products { get; set; } = [];
    public List<ProductLineUnitsInput> Targets { get; set; } = [];
    public string? UpdatedByName { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}

/// <summary>One shop's units target for one followed product.</summary>
public sealed record ProductLineUnitsInput(string OutletCode, string ItemCode, decimal Units);

public sealed class CounterMonthTargetRow
{
    /// <summary>"shops" or "vending".</summary>
    public string Business { get; set; } = string.Empty;

    /// <summary>A shop's warehouse code, or a vending centre's business partner code.</summary>
    public string Code { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    /// <summary>Where the outlet's sales come from, for an outlet with no target yet.</summary>
    public string? Hint { get; set; }

    public bool IsSaved { get; set; }
    public decimal? TargetExclVat { get; set; }
    public decimal? TargetInclVat { get; set; }
    public int? TargetDays { get; set; }
    public int SortOrder { get; set; }
    public string? UpdatedByName { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    /// <summary>A vending centre's vendors as management counts them; null when none is set.</summary>
    public int? Vendors { get; set; }
}

/// <summary>One outlet's target as saved: the API replaces the month's whole set with the list it is sent.</summary>
public sealed record CounterMonthTargetInput(
    string Business,
    string Code,
    string Label,
    decimal? TargetExclVat,
    decimal TargetInclVat,
    int? TargetDays,
    int? SortOrder,
    int? Vendors = null);

/// <summary>Whether the daily and monthly emails are on, who gets them, and what they last sent.</summary>
public sealed class SalesTrackerEmailSchedule
{
    public bool DailyEnabled { get; set; }
    public bool MonthlyEnabled { get; set; }
    public List<string> Recipients { get; set; } = [];
    public List<string> Cc { get; set; } = [];
    public List<string> Bcc { get; set; } = [];
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime? LastDailySentFor { get; set; }
    public DateTime? LastMonthlySentFor { get; set; }
}

public sealed class SalesTrackerEmailResult
{
    public string Cadence { get; set; } = string.Empty;
    public DateTime AsOf { get; set; }
    public List<string> SentTo { get; set; } = [];
    public List<string> Failed { get; set; } = [];
    public bool Skipped { get; set; }
    public string? SkipReason { get; set; }
}

/// <summary>
/// Every shop and vending centre against its month's target: one day, the month to date, and every day of
/// the month so far. Mirrors the API's <c>SalesTrackerReport</c>; money is US dollars with VAT.
/// </summary>
public sealed class SalesTrackerReport
{
    public DateTime Month { get; set; }
    public DateTime AsOf { get; set; }
    public int DaysInMonth { get; set; }

    /// <summary>True when <see cref="AsOf"/> is the month's last day: the month's final figures.</summary>
    public bool IsFinal { get; set; }

    public bool HasTargets { get; set; }
    public List<SalesTrackerOutlet> Shops { get; set; } = [];
    public List<SalesTrackerOutlet> Vending { get; set; } = [];
    public SalesTrackerOutlet ShopsTotal { get; set; } = new();
    public SalesTrackerOutlet VendingTotal { get; set; } = new();
    public SalesTrackerOutlet GrandTotal { get; set; } = new();
    public List<SalesTrackerVendingProductivity> Productivity { get; set; } = [];
    public SalesTrackerProductLines ProductLines { get; set; } = new();
    public List<SalesTrackerCurrencyAmount> OtherCurrencies { get; set; } = [];

    /// <summary>The best sellers by dollar sales before VAT: all shops, each shop, all vending, each centre.</summary>
    public SalesTrackerTopProducts TopProducts { get; set; } = new();

    public DateTime GeneratedAtUtc { get; set; }
}

/// <summary>One shop, one vending centre, or a total of them. Target-based figures are null without a target.</summary>
public sealed class SalesTrackerOutlet
{
    /// <summary>"shops", "vending" or "total".</summary>
    public string Business { get; set; } = string.Empty;

    /// <summary>A shop's warehouse or a vending centre's business partner; empty on a total.</summary>
    public string Code { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;
    public bool HasTarget { get; set; }
    public decimal? ContributionPercent { get; set; }
    public decimal? TargetExclVat { get; set; }
    public decimal? TargetInclVat { get; set; }
    public int? TargetDays { get; set; }
    public decimal? DailyTarget { get; set; }
    public int TradingDaysInMonth { get; set; }
    public int TradingDaysElapsed { get; set; }
    public int TradingDaysRemaining { get; set; }
    public SalesTrackerFigures Day { get; set; } = new();
    public SalesTrackerFigures MonthToDate { get; set; } = new();
    public decimal? MonthAchievedPercent { get; set; }
    public decimal? RemainingTarget { get; set; }
    public decimal? RequiredPerTradingDay { get; set; }
    public decimal? ProjectedMonth { get; set; }
    public List<SalesTrackerDay> Days { get; set; } = [];
}

public sealed class SalesTrackerFigures
{
    public decimal? Target { get; set; }
    public decimal Actual { get; set; }
    public decimal? Variance { get; set; }
    public decimal? AchievedPercent { get; set; }
}

/// <summary>One day of the month and the running totals to the end of it.</summary>
public sealed class SalesTrackerDay
{
    public DateTime Date { get; set; }
    public bool IsTradingDay { get; set; }
    public decimal? Target { get; set; }
    public decimal Actual { get; set; }
    public decimal? CumulativeTarget { get; set; }
    public decimal CumulativeActual { get; set; }
    public decimal? CumulativeVariance { get; set; }
    public decimal? CumulativePercent { get; set; }
}

/// <summary>One vending centre's vendors, or all of them when <see cref="Code"/> is empty.</summary>
public sealed class SalesTrackerVendingProductivity
{
    public string Code { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int ActiveVendors { get; set; }
    public int VendorsOnDay { get; set; }
    public decimal DaySales { get; set; }
    public decimal? AveragePerVendorOnDay { get; set; }
    public decimal? RequiredPerVendorOnDay { get; set; }
    public int VendorDaysToDate { get; set; }
    public int DaysTradedToDate { get; set; }
    public decimal? AverageVendorsPerDay { get; set; }
    public decimal MonthToDate { get; set; }
    public decimal? AveragePerVendorDay { get; set; }
    public decimal? TargetPerVendorDay { get; set; }
    public decimal? RequiredPerVendorDay { get; set; }
    public List<SalesTrackerVendor> Vendors { get; set; } = [];

    /// <summary>The centre's part of the vending target.</summary>
    public decimal? ContributionPercent { get; set; }

    public int InvoicesOnDay { get; set; }
    public int InvoicesToDate { get; set; }

    /// <summary>The days a vendor should have sold on by now: five of every seven, rounded down.</summary>
    public int VendorTargetDays { get; set; }

    public List<SalesTrackerVendingDay> Days { get; set; } = [];

    /// <summary>The vendors management counts the centre as having; null when none is set.</summary>
    public int? VendorCount { get; set; }

    /// <summary>The centre's target over its vendors: each vendor's month.</summary>
    public decimal? TargetPerVendorMonth { get; set; }

    /// <summary>What a vendor should have sold by now.</summary>
    public decimal? VendorTargetToDate { get; set; }
}

/// <summary>One vending centre's day, and its month to the end of it.</summary>
public sealed class SalesTrackerVendingDay
{
    public DateTime Date { get; set; }
    public int Vendors { get; set; }
    public int Invoices { get; set; }
    public decimal Sales { get; set; }
    public decimal? AveragePerVendor { get; set; }
    public int VendorDaysToDate { get; set; }
    public decimal SalesToDate { get; set; }
    public decimal? AverageToDate { get; set; }
}

public sealed class SalesTrackerVendor
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int DaysTraded { get; set; }
    public decimal MonthToDate { get; set; }
    public decimal AveragePerDay { get; set; }
    public decimal DaySales { get; set; }
}

/// <summary>A followed set of products — the new Shamiso flavours — sold at each outlet.</summary>
public sealed class SalesTrackerProductLines
{
    public string Name { get; set; } = string.Empty;
    public List<SalesTrackerProduct> Products { get; set; } = [];
    public List<SalesTrackerProductOutlet> Outlets { get; set; } = [];
    public SalesTrackerProductOutlet Total { get; set; } = new();

    /// <summary>The shops added up: what the units target is measured against.</summary>
    public SalesTrackerProductOutlet ShopsTotal { get; set; } = new();

    /// <summary>The month's units targets for the shops added up; null when none is set.</summary>
    public decimal? MonthUnitsTarget { get; set; }

    public List<SalesTrackerUnitsDay> Days { get; set; } = [];
}

/// <summary>The shops' units on one day against the day's share of the units target, and the running totals.</summary>
public sealed class SalesTrackerUnitsDay
{
    public DateTime Date { get; set; }
    public decimal? Target { get; set; }
    public decimal Units { get; set; }
    public decimal? CumulativeTarget { get; set; }
    public decimal CumulativeUnits { get; set; }
}

public sealed class SalesTrackerProduct
{
    public string ItemCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class SalesTrackerProductOutlet
{
    public string Business { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<SalesTrackerProductCell> Cells { get; set; } = [];
    public decimal DayUnits { get; set; }
    public decimal MonthUnits { get; set; }
    public decimal MonthValueExclVat { get; set; }

    /// <summary>The month's units target; null when none of its products has one.</summary>
    public decimal? MonthTarget { get; set; }

    public decimal? TargetToDate { get; set; }
}

public sealed class SalesTrackerProductCell
{
    public string ItemCode { get; set; } = string.Empty;
    public decimal DayUnits { get; set; }
    public decimal MonthUnits { get; set; }
    public decimal MonthValueExclVat { get; set; }
    public decimal? MonthTarget { get; set; }
    public decimal? TargetToDate { get; set; }
}

/// <summary>The products that sell 80% of the units: every shop together, each shop, every vending centre together, each centre.</summary>
public sealed class SalesTrackerTopProducts
{
    /// <summary>The part of the units each list's products sell between them: 80.</summary>
    public decimal CoveragePercent { get; set; }

    public List<SalesTrackerProductRanking> Rankings { get; set; } = [];
}

/// <summary>One outlet's best sellers, or a whole line of business's ("All shops", "All vending").</summary>
public sealed class SalesTrackerProductRanking
{
    public string Business { get; set; } = string.Empty;

    /// <summary>The outlet's code; empty for a whole line of business.</summary>
    public string Code { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;
    public List<SalesTrackerRankedProduct> Products { get; set; } = [];

    /// <summary>Every product sold, the best sellers among them.</summary>
    public int ProductCount { get; set; }

    public decimal DayUnits { get; set; }
    public decimal DayValueExclVat { get; set; }
    public decimal MonthUnits { get; set; }
    public decimal MonthValueExclVat { get; set; }
}

/// <summary>One best seller: units in any currency, dollar sales before VAT.</summary>
public sealed class SalesTrackerRankedProduct
{
    public int Rank { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal DayUnits { get; set; }
    public decimal DayValueExclVat { get; set; }
    public decimal MonthUnits { get; set; }
    public decimal MonthValueExclVat { get; set; }

    /// <summary>Its part of the ranking's units over the month; null when there are none.</summary>
    public decimal? SharePercent { get; set; }

    /// <summary>Its part and every better seller's together.</summary>
    public decimal? CumulativeSharePercent { get; set; }
}

/// <summary>An outlet's takings in a currency other than dollars over the month so far, in none of the figures.</summary>
public sealed class SalesTrackerCurrencyAmount
{
    public string Label { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}
