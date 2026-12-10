// Mirrors ShopInventory/Features/SalesTracker: the targets, the email schedule and a send's result.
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
}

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
}

/// <summary>One outlet's target as saved: the API replaces the month's whole set with the list it is sent.</summary>
public sealed record CounterMonthTargetInput(
    string Business,
    string Code,
    string Label,
    decimal? TargetExclVat,
    decimal TargetInclVat,
    int? TargetDays,
    int? SortOrder);

/// <summary>Whether the daily and monthly emails are on, who gets them, and what they last sent.</summary>
public sealed class SalesTrackerEmailSchedule
{
    public bool DailyEnabled { get; set; }
    public bool MonthlyEnabled { get; set; }
    public List<string> Recipients { get; set; } = [];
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
