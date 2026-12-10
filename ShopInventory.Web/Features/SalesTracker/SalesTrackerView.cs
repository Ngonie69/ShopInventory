using System.Globalization;

namespace ShopInventory.Web.Features.SalesTracker;

/// <summary>
/// What the tracker tab draws from a <see cref="SalesTrackerReport"/> beyond the figures themselves: the
/// band a percentage falls in, the day-by-day chart's columns and scale, the line that sums the month up,
/// and the flavours' short names. Kept apart from the page so it can be tested without rendering it.
/// </summary>
public static class SalesTrackerView
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    /// <summary>The bands the email colours a percentage in, so the page and the mailbox agree.</summary>
    public const decimal OnTarget = 100m;

    /// <summary>From here up to <see cref="OnTarget"/> is close; below it is behind.</summary>
    public const decimal Close = 90m;

    /// <summary>The CSS class for a percentage against its target: on target, close, behind, or none without one.</summary>
    public static string? Tone(decimal? percent) => percent switch
    {
        null => null,
        >= OnTarget => "str-good",
        >= Close => "str-warn",
        _ => "str-bad"
    };

    /// <summary>The tone of <paramref name="value"/> measured against <paramref name="target"/>.</summary>
    public static string? ToneAgainst(decimal? value, decimal? target) =>
        value is { } shown && target is > 0 ? Tone(shown / target.Value * 100m) : null;

    /// <summary>A share for a bar's width: never under nothing or past the whole bar.</summary>
    public static string Width(decimal? percent) =>
        (percent is { } value ? Math.Clamp(value, 0m, 100m) : 0m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// The chart: one column per day of the month. A day gone by carries its sales and its target; a day still
    /// to come is an empty slot, so the month's length reads at a glance.
    /// </summary>
    public static SalesTrackerChart Chart(SalesTrackerReport report)
    {
        var days = report.GrandTotal.Days;
        var peak = days.Count == 0 ? 0m : days.Max(day => Math.Max(day.Actual, day.Target ?? 0m));
        var scale = NiceCeiling(peak);

        var columns = new List<SalesTrackerChartDay>();
        var month = new DateTime(report.Month.Year, report.Month.Month, 1);
        for (var date = month; date.Month == month.Month; date = date.AddDays(1))
        {
            var day = days.FirstOrDefault(candidate => candidate.Date.Date == date);
            columns.Add(day is null
                ? new SalesTrackerChartDay(date, null, null, null, null, false, true)
                : new SalesTrackerChartDay(
                    date,
                    day.Actual,
                    day.Target,
                    Share(day.Actual, scale),
                    day.Target is > 0 ? Share(day.Target.Value, scale) : null,
                    date == report.AsOf.Date,
                    false));
        }

        return new SalesTrackerChart(columns, scale, AxisLabel(scale), AxisLabel(scale / 2m));
    }

    /// <summary>
    /// The month in a sentence or two: how many days made their target, and how the running total stands
    /// against the target to date. Nothing without targets.
    /// </summary>
    public static string? Story(SalesTrackerReport report)
    {
        var targeted = report.GrandTotal.Days.Where(day => day.Target is > 0).ToList();
        if (targeted.Count == 0)
        {
            return null;
        }

        var made = targeted.Count(day => day.Actual >= day.Target!.Value);
        var span = report.IsFinal ? $"in {report.Month.ToString("MMMM", CultureInfo.InvariantCulture)}" : "so far";
        var days = made == targeted.Count
            ? targeted.Count == 1 ? "On target on the day." : $"On target every day {span}."
            : made == 0
                ? targeted.Count == 1 ? "Under target on the day." : $"Under target every day {span}."
                : $"On target on {made} of {targeted.Count} days {span}.";

        var first = targeted[0].CumulativeVariance;
        var last = report.GrandTotal.MonthToDate.Variance;
        var running = last switch
        {
            null => null,
            < 0m when first is < 0m && targeted.Count > 1 && last.Value < first.Value =>
                $"The shortfall to date has grown from {Money(-first.Value)} on the {Ordinal(targeted[0].Date.Day)} to {Money(-last.Value)}.",
            < 0m when first is < 0m && targeted.Count > 1 && last.Value > first.Value =>
                $"The shortfall to date has narrowed from {Money(-first.Value)} on the {Ordinal(targeted[0].Date.Day)} to {Money(-last.Value)}.",
            < 0m => $"The month is {Money(-last.Value)} behind its target to date.",
            _ => $"The month is {Money(last.Value)} ahead of its target to date."
        };

        // Shops on fewer days owe nothing on a Sunday, so the group's target dips; say why once.
        var top = targeted.Max(day => day.Target!.Value);
        var dips = targeted.Any(day => day.Target!.Value < top * 0.98m)
            ? " A lower tick is a day some outlets do not trade."
            : string.Empty;

        return string.Join(' ', new[] { days, running }.Where(part => part is not null)) + dips;
    }

    /// <summary>
    /// The product names without the words they all start with: "Vanilla", "Blueberry" under "5 Litre
    /// Shamiso". A list of one, or with nothing in common, keeps its names. As the email shortens them.
    /// </summary>
    public static (string Prefix, List<string> Names) ShortNames(List<string> names)
    {
        if (names.Count < 2)
        {
            return (string.Empty, names);
        }

        var words = names.Select(name => name.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var shared = 0;
        while (words.All(word => word.Length > shared + 1)
               && words.All(word => string.Equals(word[shared], words[0][shared], StringComparison.OrdinalIgnoreCase)))
        {
            shared++;
        }

        return shared == 0
            ? (string.Empty, names)
            : (string.Join(' ', words[0].Take(shared)), words.Select(word => string.Join(' ', word.Skip(shared))).ToList());
    }

    /// <summary>The smallest round figure at or above <paramref name="value"/> for the chart's top line.</summary>
    public static decimal NiceCeiling(decimal value)
    {
        if (value <= 0m)
        {
            return 1000m;
        }

        var magnitude = 1m;
        while (magnitude * 10m <= value)
        {
            magnitude *= 10m;
        }

        foreach (var step in new[] { 1m, 1.2m, 1.5m, 1.6m, 2m, 2.5m, 3m, 4m, 5m, 6m, 8m, 10m })
        {
            if (step * magnitude >= value)
            {
                return step * magnitude;
            }
        }

        return 10m * magnitude;
    }

    private static decimal Share(decimal value, decimal scale) => scale > 0m ? Math.Clamp(value / scale * 100m, 0m, 100m) : 0m;

    private static string AxisLabel(decimal value) => value >= 1000m
        ? "$" + (value / 1000m).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : "$" + value.ToString("0", CultureInfo.InvariantCulture);

    private static string Money(decimal amount) => amount.ToString("$#,##0.00", Us);

    private static string Ordinal(int day) => day + (day % 100 is 11 or 12 or 13 ? "th" : (day % 10) switch
    {
        1 => "st",
        2 => "nd",
        3 => "rd",
        _ => "th"
    });
}

/// <summary>The day-by-day chart: a column per day, scaled to <see cref="Top"/>.</summary>
public sealed record SalesTrackerChart(List<SalesTrackerChartDay> Days, decimal Top, string TopLabel, string MiddleLabel);

/// <summary>
/// One day's column. <see cref="BarPercent"/> and <see cref="TickPercent"/> are heights as a share of the
/// chart; a day still to come has neither.
/// </summary>
public sealed record SalesTrackerChartDay(
    DateTime Date,
    decimal? Actual,
    decimal? Target,
    decimal? BarPercent,
    decimal? TickPercent,
    bool IsAsOf,
    bool IsAhead);
