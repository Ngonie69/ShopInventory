using System.Globalization;
using ShopInventory.Web.Data;

namespace ShopInventory.Web.Services;

/// <summary>
/// When a van sales management report schedule sends, and which month (or, for daily targets, which day)
/// each email carries.
/// </summary>
/// <remarks>
/// <para>
/// A schedule on chosen days sends the month that yesterday fell in: the month to date every morning, and on
/// the 1st the month just closed, in full. A monthly schedule sends the month before the one it sends in, so
/// "the 2nd at 08:00" is last month once the late handsets have synced.
/// </para>
/// <para>
/// Everything is CAT wall-clock (<see cref="PodScheduleTime"/>) until the very end, so a 07:00 schedule sends
/// at seven at the office whatever zone the server is in.
/// </para>
/// </remarks>
public static class VanManagementReportEmailCalendar
{
    /// <summary>Monday to Saturday, the trading week the vans work.</summary>
    public const int MondayToSaturday = 0b111_1110;

    /// <summary>All seven days.</summary>
    public const int EveryDay = 0b111_1111;

    /// <summary>The last day of the month a monthly schedule can name, so it falls in every month.</summary>
    public const int LatestDayOfMonth = 28;

    /// <summary>How long a failed send waits before it is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How many times one scheduled send is tried before it is left for the next. Each try reads the whole
    /// month from the API, so a broken mailbox must not have it read every few minutes all day.
    /// </summary>
    public const int MaxAttempts = 3;

    /// <summary>The week as the office reads it, Monday first.</summary>
    public static readonly DayOfWeek[] Week =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    public static VanManagementReportEmailFrequency ParseFrequency(string? value) =>
        Enum.TryParse<VanManagementReportEmailFrequency>(value, ignoreCase: true, out var parsed)
            ? parsed
            : VanManagementReportEmailFrequency.Days;

    public static VanManagementReportEmailReport ParseReport(string? value) =>
        Enum.TryParse<VanManagementReportEmailReport>(value, ignoreCase: true, out var parsed)
            ? parsed
            : VanManagementReportEmailReport.Management;

    public static int Bit(DayOfWeek day) => 1 << (int)day;

    public static bool SendsOn(int daysOfWeek, DayOfWeek day) => (daysOfWeek & Bit(day)) != 0;

    public static int DayOfMonthOf(VanManagementReportEmailSchedule schedule) =>
        Math.Clamp(schedule.DayOfMonth ?? 1, 1, LatestDayOfMonth);

    /// <summary>The latest CAT instant at or before <paramref name="nowLocal"/> it was due; null when it sends on no day.</summary>
    public static DateTime? MostRecentDueLocal(VanManagementReportEmailSchedule schedule, DateTime nowLocal)
    {
        var minute = PodScheduleTime.NormalizeMinuteOfDay(schedule.SendMinuteOfDay);

        if (ParseFrequency(schedule.Frequency) == VanManagementReportEmailFrequency.Monthly)
        {
            var day = DayOfMonthOf(schedule);
            var thisMonth = new DateTime(nowLocal.Year, nowLocal.Month, day).AddMinutes(minute);
            if (thisMonth <= nowLocal)
            {
                return thisMonth;
            }

            var previous = nowLocal.AddMonths(-1);
            return new DateTime(previous.Year, previous.Month, day).AddMinutes(minute);
        }

        // Today first, then back a week: the eighth day back is today's weekday again, already seen.
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = nowLocal.Date.AddDays(-offset);
            var due = date.AddMinutes(minute);
            if (SendsOn(schedule.DaysOfWeek, date.DayOfWeek) && due <= nowLocal)
            {
                return due;
            }
        }

        return null;
    }

    /// <summary>The next CAT instant after <paramref name="nowLocal"/> it is due; null when it sends on no day.</summary>
    public static DateTime? NextDueLocal(VanManagementReportEmailSchedule schedule, DateTime nowLocal)
    {
        var minute = PodScheduleTime.NormalizeMinuteOfDay(schedule.SendMinuteOfDay);

        if (ParseFrequency(schedule.Frequency) == VanManagementReportEmailFrequency.Monthly)
        {
            var day = DayOfMonthOf(schedule);
            var thisMonth = new DateTime(nowLocal.Year, nowLocal.Month, day).AddMinutes(minute);
            if (thisMonth > nowLocal)
            {
                return thisMonth;
            }

            var next = nowLocal.AddMonths(1);
            return new DateTime(next.Year, next.Month, day).AddMinutes(minute);
        }

        for (var offset = 0; offset <= 7; offset++)
        {
            var date = nowLocal.Date.AddDays(offset);
            var due = date.AddMinutes(minute);
            if (SendsOn(schedule.DaysOfWeek, date.DayOfWeek) && due > nowLocal)
            {
                return due;
            }
        }

        return null;
    }

    /// <summary>
    /// The CAT instant the background job should send for now, or null when there is nothing to send: it is
    /// paused, already sent, was saved after that time, or that send has failed and is waiting or spent.
    /// </summary>
    /// <remarks>
    /// Only the latest due time is ever sent. A server that was off for three mornings sends one email when
    /// it is back, the latest month to date, not three of the same month.
    /// </remarks>
    public static DateTime? DueToSendLocal(VanManagementReportEmailSchedule schedule, DateTime nowUtc)
    {
        if (!schedule.Enabled)
        {
            return null;
        }

        var dueLocal = MostRecentDueLocal(schedule, PodScheduleTime.ToLocal(nowUtc));
        if (dueLocal is null)
        {
            return null;
        }

        var dueUtc = PodScheduleTime.ToUtc(dueLocal.Value);

        if (schedule.LastSentUtc is { } sent && dueUtc <= sent)
        {
            return null;
        }

        if (dueUtc <= schedule.AnchorDateUtc)
        {
            return null;
        }

        if (schedule.LastFailedDueUtc == dueUtc &&
            (schedule.FailedAttempts >= MaxAttempts ||
             (schedule.LastAttemptUtc is { } attempted && nowUtc - attempted < RetryAfter)))
        {
            return null;
        }

        return dueLocal;
    }

    /// <summary>The first of the month an email sent at <paramref name="sendLocal"/> carries.</summary>
    public static DateTime MonthReported(VanManagementReportEmailFrequency frequency, DateTime sendLocal)
    {
        if (frequency == VanManagementReportEmailFrequency.Monthly)
        {
            return new DateTime(sendLocal.Year, sendLocal.Month, 1).AddMonths(-1);
        }

        var yesterday = sendLocal.Date.AddDays(-1);
        return new DateTime(yesterday.Year, yesterday.Month, 1);
    }

    /// <summary>
    /// The trading day a daily targets email sent at <paramref name="sendLocal"/> carries: yesterday on a
    /// schedule of chosen days, the last day of the month before on a monthly one. The vans do not work on
    /// Sundays, so a Sunday is read as the Saturday before it, and Monday's email has Saturday.
    /// </summary>
    /// <remarks>
    /// The month the email reports is the month of this day, which is not always the month
    /// <see cref="MonthReported"/> names: on Monday the 2nd, yesterday is Sunday the 1st and the day carried is
    /// Saturday, the last day of the month before.
    /// </remarks>
    public static DateTime DayReported(VanManagementReportEmailFrequency frequency, DateTime sendLocal)
    {
        var day = frequency == VanManagementReportEmailFrequency.Monthly
            ? new DateTime(sendLocal.Year, sendLocal.Month, 1).AddDays(-1)
            : sendLocal.Date.AddDays(-1);

        return day.DayOfWeek == DayOfWeek.Sunday ? day.AddDays(-1) : day;
    }

    /// <summary>"Mon–Sat at 07:00 CAT", "Mondays at 07:00 CAT", "The 1st of each month at 07:00 CAT".</summary>
    public static string Describe(VanManagementReportEmailSchedule schedule)
    {
        var at = $"at {PodScheduleTime.FormatTimeWithZone(schedule.SendMinuteOfDay)}";

        if (ParseFrequency(schedule.Frequency) == VanManagementReportEmailFrequency.Monthly)
        {
            return $"The {Ordinal(DayOfMonthOf(schedule))} of each month {at}";
        }

        return $"{DescribeDays(schedule.DaysOfWeek)} {at}";
    }

    public static string DescribeDays(int daysOfWeek)
    {
        var days = Week.Where(day => SendsOn(daysOfWeek, day)).ToList();

        if (days.Count == 0)
        {
            return "No days";
        }

        if (days.Count == 7)
        {
            return "Every day";
        }

        if (days.Count == 1)
        {
            return days[0] + "s";
        }

        // A run of two or more days in the Monday-first week reads as a range: "Mon–Fri", "Mon–Sat".
        var first = Array.IndexOf(Week, days[0]);
        var last = Array.IndexOf(Week, days[^1]);
        if (days.Count > 2 && last - first + 1 == days.Count)
        {
            return $"{Short(days[0])}–{Short(days[^1])}";
        }

        return string.Join(", ", days.Select(Short));
    }

    public static string Short(DayOfWeek day) =>
        CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day);

    public static string Ordinal(int day) => day switch
    {
        1 or 21 or 31 => $"{day}st",
        2 or 22 => $"{day}nd",
        3 or 23 => $"{day}rd",
        _ => $"{day}th"
    };
}
