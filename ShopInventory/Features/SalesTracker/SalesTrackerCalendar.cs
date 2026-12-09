namespace ShopInventory.Features.SalesTracker;

/// <summary>
/// Which days of a month an outlet is expected to trade, from the number of days management spreads its
/// target over.
/// </summary>
/// <remarks>
/// <para>
/// Management states a basis, not a calendar: "31 days" for the vending centres and Machipisa, "26 days"
/// for the Factory, Graniteside and Bulawayo shops. December 2026 has 31 days; take away its four Sundays
/// and Christmas Day and 26 are left, so a 26-day outlet is read as closed on Sundays and the two
/// holidays every shop closes for, Christmas Day and New Year's Day.
/// </para>
/// <para>
/// Three calendars are tried — every day; Monday to Saturday without the holidays; Monday to Friday without
/// them — and the one whose length is nearest the basis is used. When it is not exactly the basis (a month
/// with five Sundays, say), the target is still spread evenly over the calendar's days, so by the month's
/// last trading day the cumulative target is exactly the month's target.
/// </para>
/// </remarks>
public static class SalesTrackerCalendar
{
    public static DateTime MonthOf(DateTime date) => new(date.Year, date.Month, 1);

    public static int DaysIn(DateTime month) => DateTime.DaysInMonth(month.Year, month.Month);

    /// <summary>The days of <paramref name="month"/> an outlet on <paramref name="targetDays"/> trades, in order.</summary>
    public static List<DateTime> TradingDays(DateTime month, int targetDays)
    {
        var first = MonthOf(month);
        var every = Enumerable.Range(0, DaysIn(first)).Select(offset => first.AddDays(offset)).ToList();
        if (targetDays >= every.Count)
        {
            return every;
        }

        var sixDays = every.Where(day => day.DayOfWeek != DayOfWeek.Sunday && !IsClosedHoliday(day)).ToList();
        var fiveDays = sixDays.Where(day => day.DayOfWeek != DayOfWeek.Saturday).ToList();

        return new[] { every, sixDays, fiveDays }
            .OrderBy(calendar => Math.Abs(calendar.Count - targetDays))
            .ThenByDescending(calendar => calendar.Count)
            .First();
    }

    /// <summary>The holidays every shop is closed for.</summary>
    public static bool IsClosedHoliday(DateTime day) =>
        (day.Month == 12 && day.Day == 25) || (day.Month == 1 && day.Day == 1);
}
