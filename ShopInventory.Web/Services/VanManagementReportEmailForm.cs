using System.Globalization;
using ShopInventory.Web.Data;

namespace ShopInventory.Web.Services;

/// <summary>
/// The fields of a management report email schedule while someone is editing it, apart from the schedule
/// they came from so Cancel leaves it untouched. Shared by the editor on the report and the one under
/// Settings → Email Reports, so both refuse the same mistakes and say back the same thing.
/// </summary>
public sealed class VanManagementReportEmailForm
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public int Id { get; private init; }

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public string Frequency { get; set; } = nameof(VanManagementReportEmailFrequency.Days);

    public int Days { get; set; } = VanManagementReportEmailCalendar.MondayToSaturday;

    /// <summary>1-28, as text for a select.</summary>
    public string DayOfMonth { get; set; } = "1";

    /// <summary>"HH:mm", CAT.</summary>
    public string Time { get; set; } = "07:00";

    /// <summary>The product group id as text; empty for none.</summary>
    public string Group { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;

    public string Cc { get; set; } = string.Empty;

    public bool IsNew => Id == 0;

    public bool IsMonthly =>
        VanManagementReportEmailCalendar.ParseFrequency(Frequency) == VanManagementReportEmailFrequency.Monthly;

    /// <summary>A new schedule: Monday to Saturday at seven, counting <paramref name="groupId"/>.</summary>
    public static VanManagementReportEmailForm New(string? groupId) => new() { Group = groupId ?? string.Empty };

    public static VanManagementReportEmailForm From(VanManagementReportEmailSchedule schedule) => new()
    {
        Id = schedule.Id,
        Name = schedule.Name,
        Enabled = schedule.Enabled,
        Frequency = VanManagementReportEmailCalendar.ParseFrequency(schedule.Frequency).ToString(),
        Days = schedule.DaysOfWeek,
        DayOfMonth = VanManagementReportEmailCalendar.DayOfMonthOf(schedule).ToString(Invariant),
        Time = PodScheduleTime.FormatTime(schedule.SendMinuteOfDay),
        Group = schedule.ProductGroupId?.ToString(Invariant) ?? string.Empty,
        To = string.Join(", ", EmailRecipientParser.Parse(schedule.ToRecipients)),
        Cc = string.Join(", ", EmailRecipientParser.Parse(schedule.CcRecipients))
    };

    public void ToggleDay(DayOfWeek day) => Days ^= VanManagementReportEmailCalendar.Bit(day);

    /// <summary>
    /// "HH:mm" as a time of day. A time input can hand back "HH:mm:ss", and a hand-typed one anything.
    /// </summary>
    public bool TryReadTime(out int minuteOfDay)
    {
        minuteOfDay = 0;
        if (!TimeSpan.TryParse(Time, Invariant, out var time) || time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
        {
            return false;
        }

        minuteOfDay = PodScheduleTime.FromTimeOfDay(time);
        return true;
    }

    /// <summary>The schedule these fields describe, or why they do not describe one.</summary>
    public (VanManagementReportEmailSchedule? Schedule, string? Problem) Build()
    {
        var name = Name.Trim();
        if (name.Length == 0)
        {
            return (null, "Give it a name, so the office can tell it from the others.");
        }

        var monthly = IsMonthly;
        if (!monthly && (Days & VanManagementReportEmailCalendar.EveryDay) == 0)
        {
            return (null, "Choose at least one day for it to send on.");
        }

        if (!TryReadTime(out var minuteOfDay))
        {
            return (null, "Choose the time it sends.");
        }

        var (to, badTo) = EmailRecipientParser.Validate(To);
        if (badTo.Count > 0)
        {
            return (null, $"Not an email address: {string.Join(", ", badTo)}.");
        }

        if (to.Count == 0)
        {
            return (null, "Add at least one person to send it to.");
        }

        var (cc, badCc) = EmailRecipientParser.Validate(Cc);
        if (badCc.Count > 0)
        {
            return (null, $"Not an email address in Cc: {string.Join(", ", badCc)}.");
        }

        return (new VanManagementReportEmailSchedule
        {
            Id = Id,
            Name = name,
            Enabled = Enabled,
            Frequency = monthly
                ? nameof(VanManagementReportEmailFrequency.Monthly)
                : nameof(VanManagementReportEmailFrequency.Days),
            // A monthly schedule keeps the days it had, so switching back does not lose them.
            DaysOfWeek = Days,
            DayOfMonth = monthly && int.TryParse(DayOfMonth, NumberStyles.Integer, Invariant, out var day)
                ? Math.Clamp(day, 1, VanManagementReportEmailCalendar.LatestDayOfMonth)
                : monthly ? 1 : null,
            SendMinuteOfDay = minuteOfDay,
            ProductGroupId = int.TryParse(Group, NumberStyles.Integer, Invariant, out var group) ? group : null,
            ToRecipients = string.Join(", ", to),
            CcRecipients = string.Join(", ", cc)
        }, null);
    }

    /// <summary>
    /// What the schedule will do, said back before it is saved: "Mon–Fri at 06:30 CAT. The next email goes
    /// tomorrow 06:30 and carries December 2026 to date."
    /// </summary>
    public string Hint(DateTime nowLocal)
    {
        var probe = new VanManagementReportEmailSchedule
        {
            Frequency = IsMonthly ? nameof(VanManagementReportEmailFrequency.Monthly) : nameof(VanManagementReportEmailFrequency.Days),
            DaysOfWeek = Days,
            DayOfMonth = int.TryParse(DayOfMonth, NumberStyles.Integer, Invariant, out var day) ? day : 1,
            SendMinuteOfDay = TryReadTime(out var minute) ? minute : 7 * 60
        };

        if (VanManagementReportEmailCalendar.NextDueLocal(probe, nowLocal) is not { } next)
        {
            return "Choose a day for it to send on.";
        }

        var month = VanManagementReportEmailCalendar.MonthReported(VanManagementReportEmailCalendar.ParseFrequency(probe.Frequency), next);
        var monthName = month.ToString("MMMM yyyy", Invariant);
        var carries = month.AddMonths(1) <= next.Date ? $"{monthName}, the month closed" : $"{monthName} to date";

        return $"{VanManagementReportEmailCalendar.Describe(probe)}. The next email goes " +
               $"{VanManagementReportEmailText.Moment(PodScheduleTime.ToUtc(next), nowLocal)} and carries {carries}.";
    }
}

/// <summary>How the schedule lists say when things happened, the same on the report and under Settings.</summary>
public static class VanManagementReportEmailText
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>A UTC instant as the office reads it: "today 07:00", "tomorrow 06:30", "Wed 2 Dec 07:00".</summary>
    public static string Moment(DateTime utc, DateTime nowLocal)
    {
        var local = PodScheduleTime.ToLocal(utc);
        var today = nowLocal.Date;

        if (local.Date == today)
        {
            return $"today {local.ToString("HH:mm", Invariant)}";
        }

        if (local.Date == today.AddDays(1))
        {
            return $"tomorrow {local.ToString("HH:mm", Invariant)}";
        }

        if (local.Date == today.AddDays(-1))
        {
            return $"yesterday {local.ToString("HH:mm", Invariant)}";
        }

        return local.ToString(local.Year == today.Year ? "ddd d MMM HH:mm" : "d MMM yyyy HH:mm", Invariant);
    }

    /// <summary>When it next sends, "Paused", or why it never will.</summary>
    public static string Next(VanManagementReportEmailSchedule schedule, DateTime nowLocal)
    {
        if (!schedule.Enabled)
        {
            return "Paused";
        }

        return VanManagementReportEmailCalendar.NextDueLocal(schedule, nowLocal) is { } next
            ? Moment(PodScheduleTime.ToUtc(next), nowLocal)
            : "Never: no days chosen";
    }

    /// <summary>"today 13:06 · November 2026", or "Never".</summary>
    public static string LastSent(VanManagementReportEmailSchedule schedule, DateTime nowLocal) =>
        schedule.LastSentUtc is { } sent
            ? Moment(sent, nowLocal) + (schedule.LastSentMonth is { } month ? $" · {month.ToString("MMMM yyyy", Invariant)}" : string.Empty)
            : "Never";

    /// <summary>"3 recipients · 1 cc".</summary>
    public static string Recipients(VanManagementReportEmailSchedule schedule)
    {
        var to = EmailRecipientParser.Parse(schedule.ToRecipients).Count;
        var cc = EmailRecipientParser.Parse(schedule.CcRecipients).Count;
        return $"{to} recipient{(to == 1 ? string.Empty : "s")}" + (cc > 0 ? $" · {cc} cc" : string.Empty);
    }

    /// <summary>The lead-in to a failed send's reason.</summary>
    public static string Failure(VanManagementReportEmailSchedule schedule, DateTime nowLocal)
    {
        var when = schedule.LastAttemptUtc is { } attempted ? Moment(attempted, nowLocal) : "recently";
        return schedule.FailedAttempts >= VanManagementReportEmailCalendar.MaxAttempts
            ? $"Not sent {when} after {schedule.FailedAttempts} tries; it will try again at its next time"
            : $"Not sent {when} (try {schedule.FailedAttempts} of {VanManagementReportEmailCalendar.MaxAttempts}; it tries again in {VanManagementReportEmailCalendar.RetryAfter.TotalMinutes:0} minutes)";
    }

    /// <summary>The month a schedule carries, as its tag: "Month to date" or "Month closed".</summary>
    public static string Tag(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailCalendar.ParseFrequency(schedule.Frequency) == VanManagementReportEmailFrequency.Monthly
            ? "Month closed"
            : "Month to date";
}
