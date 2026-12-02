using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The van sales management report's email schedules: when one is due, which month it carries, how a failed
/// send is retried and never repeated, and what the email says. December 2026 starts on a Tuesday.
/// </summary>
public sealed class VanManagementReportEmailScheduleTests
{
    private static readonly DateTime Tuesday1Dec = new(2026, 12, 1);

    private static VanManagementReportEmailSchedule MondayToSaturdayAtSeven(DateTime? anchorUtc = null) => new()
    {
        Name = "Directors",
        Frequency = nameof(VanManagementReportEmailFrequency.Days),
        DaysOfWeek = VanManagementReportEmailCalendar.MondayToSaturday,
        SendMinuteOfDay = 7 * 60,
        ToRecipients = "md@example.com",
        AnchorDateUtc = anchorUtc ?? new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static DateTime CatToUtc(DateTime local) => PodScheduleTime.ToUtc(local);

    [Fact]
    public void A_day_schedule_is_due_at_its_time_on_its_days_and_skips_the_others()
    {
        var schedule = MondayToSaturdayAtSeven();

        // Tuesday before seven: Monday's send is the latest.
        Assert.Equal(new DateTime(2026, 11, 30, 7, 0, 0), VanManagementReportEmailCalendar.MostRecentDueLocal(schedule, Tuesday1Dec.AddHours(6.9)));
        Assert.Equal(Tuesday1Dec.AddHours(7), VanManagementReportEmailCalendar.MostRecentDueLocal(schedule, Tuesday1Dec.AddHours(7)));

        // Sunday 6 December is not a day it sends: Saturday's is the latest and Monday's the next.
        var sunday = new DateTime(2026, 12, 6, 9, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 5, 7, 0, 0), VanManagementReportEmailCalendar.MostRecentDueLocal(schedule, sunday));
        Assert.Equal(new DateTime(2026, 12, 7, 7, 0, 0), VanManagementReportEmailCalendar.NextDueLocal(schedule, sunday));
    }

    [Fact]
    public void A_monthly_schedule_is_due_on_its_day_and_carries_the_month_before()
    {
        var schedule = MondayToSaturdayAtSeven();
        schedule.Frequency = nameof(VanManagementReportEmailFrequency.Monthly);
        schedule.DayOfMonth = 2;
        schedule.SendMinuteOfDay = 8 * 60;

        var now = Tuesday1Dec.AddHours(10);
        Assert.Equal(new DateTime(2026, 11, 2, 8, 0, 0), VanManagementReportEmailCalendar.MostRecentDueLocal(schedule, now));
        Assert.Equal(new DateTime(2026, 12, 2, 8, 0, 0), VanManagementReportEmailCalendar.NextDueLocal(schedule, now));
        Assert.Equal(new DateTime(2026, 11, 1), VanManagementReportEmailCalendar.MonthReported(VanManagementReportEmailFrequency.Monthly, new DateTime(2026, 12, 2, 8, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 1), VanManagementReportEmailCalendar.MonthReported(VanManagementReportEmailFrequency.Monthly, new DateTime(2027, 1, 2, 8, 0, 0)));
    }

    [Theory]
    [InlineData("2026-12-01T07:00:00", "2026-11-01")] // the 1st: the month just closed, in full
    [InlineData("2026-12-02T07:00:00", "2026-12-01")] // the 2nd on: the month to date
    [InlineData("2026-12-31T18:00:00", "2026-12-01")]
    [InlineData("2027-01-01T07:00:00", "2026-12-01")]
    public void A_day_schedule_carries_the_month_yesterday_fell_in(string sendLocal, string expectedMonth)
    {
        Assert.Equal(
            DateTime.Parse(expectedMonth),
            VanManagementReportEmailCalendar.MonthReported(VanManagementReportEmailFrequency.Days, DateTime.Parse(sendLocal)));
    }

    [Fact]
    public void It_is_sent_once_its_time_passes_and_not_again()
    {
        var schedule = MondayToSaturdayAtSeven();
        var due = Tuesday1Dec.AddHours(7);

        // Monday's went out; before seven on Tuesday there is nothing to send.
        schedule.LastSentUtc = CatToUtc(new DateTime(2026, 11, 30, 7, 0, 30));
        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(Tuesday1Dec.AddHours(6.5))));
        Assert.Equal(due, VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(due.AddSeconds(20))));

        schedule.LastSentUtc = CatToUtc(due.AddSeconds(40));
        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(due.AddMinutes(1))));
    }

    [Fact]
    public void A_schedule_saved_after_its_time_waits_for_the_next_one()
    {
        // Set up at nine on Tuesday for seven: nothing goes today, Wednesday's does.
        var schedule = MondayToSaturdayAtSeven(anchorUtc: CatToUtc(Tuesday1Dec.AddHours(9)));

        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(Tuesday1Dec.AddHours(9.5))));
        Assert.Equal(
            new DateTime(2026, 12, 2, 7, 0, 0),
            VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(new DateTime(2026, 12, 2, 7, 1, 0))));
    }

    [Fact]
    public void A_server_that_was_off_for_days_sends_only_the_latest()
    {
        var schedule = MondayToSaturdayAtSeven();
        schedule.LastSentUtc = CatToUtc(new DateTime(2026, 11, 27, 7, 0, 5)); // Friday

        Assert.Equal(Tuesday1Dec.AddHours(7), VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(Tuesday1Dec.AddHours(11))));
    }

    [Fact]
    public void A_paused_schedule_or_one_with_no_days_sends_nothing()
    {
        var paused = MondayToSaturdayAtSeven();
        paused.Enabled = false;
        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(paused, CatToUtc(Tuesday1Dec.AddHours(8))));

        var noDays = MondayToSaturdayAtSeven();
        noDays.DaysOfWeek = 0;
        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(noDays, CatToUtc(Tuesday1Dec.AddHours(8))));
        Assert.Null(VanManagementReportEmailCalendar.NextDueLocal(noDays, Tuesday1Dec.AddHours(8)));
    }

    [Fact]
    public void A_failed_send_is_retried_after_a_wait_a_few_times_then_left_for_the_next()
    {
        var schedule = MondayToSaturdayAtSeven();
        schedule.LastSentUtc = CatToUtc(new DateTime(2026, 11, 30, 7, 0, 5));
        var dueLocal = Tuesday1Dec.AddHours(7);
        var dueUtc = CatToUtc(dueLocal);

        schedule.LastFailedDueUtc = dueUtc;
        schedule.FailedAttempts = 1;
        schedule.LastAttemptUtc = dueUtc.AddMinutes(1);

        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(schedule, dueUtc.AddMinutes(10)));
        Assert.Equal(dueLocal, VanManagementReportEmailCalendar.DueToSendLocal(schedule, dueUtc.AddMinutes(17)));

        schedule.FailedAttempts = VanManagementReportEmailCalendar.MaxAttempts;
        Assert.Null(VanManagementReportEmailCalendar.DueToSendLocal(schedule, dueUtc.AddHours(5)));

        // The next morning is a new send, whatever happened to this one.
        Assert.Equal(
            new DateTime(2026, 12, 2, 7, 0, 0),
            VanManagementReportEmailCalendar.DueToSendLocal(schedule, CatToUtc(new DateTime(2026, 12, 2, 7, 0, 30))));
    }

    [Theory]
    [InlineData(VanManagementReportEmailCalendar.MondayToSaturday, "Mon–Sat at 07:00 CAT")]
    [InlineData(VanManagementReportEmailCalendar.EveryDay, "Every day at 07:00 CAT")]
    [InlineData(1 << (int)DayOfWeek.Monday, "Mondays at 07:00 CAT")]
    [InlineData((1 << (int)DayOfWeek.Monday) | (1 << (int)DayOfWeek.Wednesday) | (1 << (int)DayOfWeek.Friday), "Mon, Wed, Fri at 07:00 CAT")]
    [InlineData((1 << (int)DayOfWeek.Saturday) | (1 << (int)DayOfWeek.Sunday), "Sat, Sun at 07:00 CAT")]
    public void It_says_when_it_sends(int days, string expected)
    {
        var schedule = MondayToSaturdayAtSeven();
        schedule.DaysOfWeek = days;

        Assert.Equal(expected, VanManagementReportEmailCalendar.Describe(schedule));
    }

    [Fact]
    public void A_monthly_schedule_says_its_day()
    {
        var schedule = MondayToSaturdayAtSeven();
        schedule.Frequency = nameof(VanManagementReportEmailFrequency.Monthly);
        schedule.DayOfMonth = 2;

        Assert.Equal("The 2nd of each month at 07:00 CAT", VanManagementReportEmailCalendar.Describe(schedule));
    }

    [Fact]
    public void A_mistyped_address_is_named_rather_than_dropped()
    {
        var (valid, invalid) = EmailRecipientParser.Validate("md@example.com; nope,\nops@example.com, MD@example.com, \"Doe, Jane\" <jane@example.com>");

        Assert.Equal(["md@example.com", "ops@example.com", "\"Doe, Jane\" <jane@example.com>"], valid);
        Assert.Equal(["nope"], invalid);
    }

    [Theory]
    [InlineData("", "md@example.com", "Give it a name")]
    [InlineData("Directors", "", "Add at least one person")]
    [InlineData("Directors", "md@example.com, nope", "Not an email address: nope.")]
    public void The_editor_refuses_what_cannot_be_sent(string name, string to, string problem)
    {
        var form = VanManagementReportEmailForm.New(groupId: "3");
        form.Name = name;
        form.To = to;

        var (schedule, refused) = form.Build();

        Assert.Null(schedule);
        Assert.StartsWith(problem, refused);
    }

    [Fact]
    public void The_editor_refuses_a_day_schedule_with_no_days()
    {
        var form = VanManagementReportEmailForm.New(groupId: null);
        form.Name = "Directors";
        form.To = "md@example.com";
        form.Days = 0;

        Assert.Equal("Choose at least one day for it to send on.", form.Build().Problem);
    }

    [Fact]
    public void The_editor_round_trips_a_saved_schedule_and_says_what_it_will_do()
    {
        var saved = MondayToSaturdayAtSeven();
        saved.Id = 4;
        saved.ProductGroupId = 3;
        saved.SendMinuteOfDay = 6 * 60 + 30;
        saved.CcRecipients = "Finance <finance@example.com>";

        var form = VanManagementReportEmailForm.From(saved);
        form.ToggleDay(DayOfWeek.Saturday);
        var (schedule, problem) = form.Build();

        Assert.Null(problem);
        Assert.Equal(4, schedule!.Id);
        Assert.Equal(3, schedule.ProductGroupId);
        Assert.Equal(6 * 60 + 30, schedule.SendMinuteOfDay);
        Assert.Null(schedule.DayOfMonth);
        Assert.Equal("Mon–Fri at 06:30 CAT", VanManagementReportEmailCalendar.Describe(schedule));
        Assert.Equal(
            "Mon–Fri at 06:30 CAT. The next email goes tomorrow 06:30 and carries December 2026 to date.",
            form.Hint(Tuesday1Dec.AddHours(13)));

        form.Frequency = nameof(VanManagementReportEmailFrequency.Monthly);
        form.DayOfMonth = "2";
        Assert.Equal(
            "The 2nd of each month at 06:30 CAT. The next email goes tomorrow 06:30 and carries November 2026, the month closed.",
            form.Hint(Tuesday1Dec.AddHours(13)));
        Assert.Equal(2, form.Build().Schedule!.DayOfMonth);
    }

    [Theory]
    [InlineData("06:30", true, 390)]
    [InlineData("06:30:00", true, 390)]
    [InlineData("25:00", false, 0)]
    [InlineData("", false, 0)]
    public void The_editor_reads_the_time_a_time_input_hands_back(string time, bool ok, int minuteOfDay)
    {
        var form = VanManagementReportEmailForm.New(null);
        form.Time = time;

        Assert.Equal(ok, form.TryReadTime(out var minute));
        Assert.Equal(minuteOfDay, minute);
    }

    [Fact]
    public void The_email_carries_the_headline_and_encodes_what_people_typed()
    {
        var report = VanManagementReportBuilder.Build(Truck("Van <East> & Co"), null, "Shamiso new flavours");
        var schedule = MondayToSaturdayAtSeven();
        schedule.Name = "Directors <morning>";

        var body = VanManagementReportEmailService.Body(report, schedule, closed: false, notes: ["Names could not be read."], link: "https://sis.example.com/van-sales/reports/management?from=2026-12-01&to=2026-12-31&group=3");

        Assert.Contains("Van sales management report · December 2026", body);
        Assert.Contains("Reporting through <b>1 December 2026</b>", body);
        Assert.Contains("$8,150", body);
        Assert.Contains("Van &lt;East&gt; &amp; Co", body);
        Assert.DoesNotContain("Van <East>", body);
        Assert.Contains("Directors &lt;morning&gt;", body);
        Assert.Contains("Names could not be read.", body);
        Assert.Contains("group=3", body);
        Assert.Contains("Mon–Sat at 07:00 CAT", body);
        Assert.Contains("Change it under Settings → Email Reports.", body);
    }

    /// <summary>The email is the management report's own figures: every amount before VAT, and it says so.</summary>
    [Fact]
    public void The_email_says_its_amounts_are_before_vat_and_shows_no_figure_with_vat()
    {
        var report = VanManagementReportBuilder.Build(Truck("East"), null, null);

        var body = VanManagementReportEmailService.Body(report, MondayToSaturdayAtSeven(), closed: false, notes: [], link: "https://sis.example.com/van-sales/reports/management");

        Assert.Contains("amounts in US$ before VAT", body);
        Assert.Contains("All amounts are US dollars before VAT.", body);
        Assert.Contains("Month target", body);
        Assert.DoesNotContain("target with VAT", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Declared", body);
    }

    [Fact]
    public void The_subject_says_whether_the_month_is_to_date_or_closed()
    {
        var report = VanManagementReportBuilder.Build(Truck("East"), null, null);

        Assert.Equal("Van sales management report – December 2026 to 1 Dec", VanManagementReportEmailService.Subject(report, closed: false));
        Assert.Equal("Van sales management report – December 2026, month closed", VanManagementReportEmailService.Subject(report, closed: true));
    }

    /// <summary>December 2026 with one truck that sold $8,150 on the 1st.</summary>
    private static VanDailyTruckReportResponse Truck(string name)
    {
        var day = new VanDailyTruckDay
        {
            RouteId = 1,
            RouteCode = "R1",
            RouteName = name,
            TradingDate = Tuesday1Dec,
            IsWorkingDay = true,
            IsComplete = true,
            HasDayRecord = true,
            HasActivity = true,
            Sales = 8150m,
            Cash = 8150m,
            SalesCount = 95,
            DailySalesTarget = 25000m
        };

        VanDailyTruckSummary Summary(int? id, string routeName) => new()
        {
            RouteId = id,
            RouteCode = id is null ? string.Empty : "R1",
            RouteName = routeName,
            DailySalesTarget = 25000m,
            PeriodTarget = 632500m,
            Sales = 8150m,
            SalesCount = 95,
            DaysReported = 1,
            WorkingDaysElapsed = 1,
            CustomersVisited = 141
        };

        return new VanDailyTruckReportResponse
        {
            FromDate = Tuesday1Dec,
            ToDate = new DateTime(2026, 12, 31),
            GeneratedAtUtc = new DateTime(2026, 12, 1, 10, 40, 0, DateTimeKind.Utc),
            WorkingDays = 26,
            WorkingDaysElapsed = 1,
            Trucks = [Summary(1, name)],
            Days = [day],
            Total = Summary(null, "All trucks"),
            AmountsBeforeVat = true,
            TargetVatRate = 0.155m
        };
    }
}
