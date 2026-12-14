using System.Diagnostics;
using System.Globalization;
using System.Text;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// The daily report email: one day's time out and time in, CCR, PCR, customers on the route, planned, visited
/// and newly added, sales against the daily target,
/// sales to date against the target to date, and kilometres, truck by truck. Kept short on purpose; the
/// detailed management report is the month-end email. The same figures go with it as a workbook, with each
/// truck day by day this month and every truck-day behind them.
/// </summary>
public sealed partial class VanManagementReportEmailService
{
    private async Task<VanManagementReportEmailResult> SendDailyTargetsAsync(
        VanManagementReportEmailSchedule schedule,
        DateTime sendLocal,
        string triggeredBy,
        CancellationToken cancellationToken)
    {
        var frequency = VanManagementReportEmailCalendar.ParseFrequency(schedule.Frequency);
        var day = VanManagementReportEmailCalendar.DayReported(frequency, sendLocal);
        var month = new DateTime(day.Year, day.Month, 1);
        var fromDate = month;
        var toDate = month.AddMonths(1).AddDays(-1);
        var to = EmailRecipientParser.Parse(schedule.ToRecipients);
        var cc = EmailRecipientParser.Parse(schedule.CcRecipients);
        var elapsed = Stopwatch.StartNew();

        VanManagementReportEmailResult Fail(string message)
        {
            logger.LogWarning(
                "Van daily report email for {Day:yyyy-MM-dd} not sent. Schedule={ScheduleName} (#{ScheduleId}), TriggeredBy={TriggeredBy}, ElapsedMs={ElapsedMs}: {Reason}",
                day, schedule.Name, schedule.Id, triggeredBy, elapsed.ElapsedMilliseconds, message);
            return new VanManagementReportEmailResult(false, message, month);
        }

        if (to.Count == 0)
        {
            return Fail("Add at least one To address that is a valid email address.");
        }

        try
        {
            var notes = new List<string>();

            // The whole month, as the management report reads it, so the month target is the same figure.
            var truckResult = await vanSalesReports.GetDailyTruckReportBeforeVatAsync(fromDate, toDate, cancellationToken);
            if (truckResult.Value is not { } truck)
            {
                return Fail($"The daily truck report could not be read: {truckResult.Error}");
            }

            if (truck.Trucks.Count == 0)
            {
                return Fail("There are no live selling routes to report on. Add them under Van Sales, Routes.");
            }

            await NameTrucksAsync(truck, notes, cancellationToken);

            var report = VanDailyTargetsBuilder.Build(truck, day);
            var fileName = DailyWorkbookName(report);
            byte[]? workbook = null;

            // The email is the report; the workbook goes with it. One that cannot be made does not hold the email back.
            try
            {
                workbook = exportService.ExportVanDailyReportToExcel(report, truck);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Van daily report workbook for {Day:yyyy-MM-dd} could not be made; the email goes without it. Schedule={ScheduleName} (#{ScheduleId})", day, schedule.Name, schedule.Id);
                notes.Add($"The workbook could not be made, so none is attached: {ex.Message}");
            }

            var subject = DailySubject(report);
            var body = DailyBody(report, schedule, notes, DayLink(fromDate, toDate, day), workbook is null ? null : fileName);

            var sent = await emailService.SendEmailWithDiagnosticsAsync(
                to,
                cc,
                subject,
                body,
                attachments: workbook is null ? null : [new EmailAttachmentContent(fileName, ExcelContentType, workbook)],
                cancellationToken: cancellationToken);
            if (!sent.Success)
            {
                var stage = string.IsNullOrWhiteSpace(sent.FailureStage) ? string.Empty : $" ({sent.FailureStage})";
                return Fail($"The email server would not send it{stage}: {sent.FailureMessage ?? "no reason given"}");
            }

            logger.LogInformation(
                "Van daily report for {Day:yyyy-MM-dd} emailed to {Recipients} (cc {CcCount}). Schedule={ScheduleName} (#{ScheduleId}), TriggeredBy={TriggeredBy}, TrucksReporting={TrucksReporting}/{Trucks}, Sales={Sales}, WorkbookBytes={WorkbookBytes}, ElapsedMs={ElapsedMs}",
                day, string.Join(", ", to), cc.Count, schedule.Name, schedule.Id, triggeredBy,
                report.TrucksReporting, report.Trucks.Count, report.Fleet.Sales, workbook?.LongLength ?? 0, elapsed.ElapsedMilliseconds);

            var people = to.Count + cc.Count;
            return new VanManagementReportEmailResult(
                true,
                $"{day.ToString("ddd d MMM", Us)} sent to {people} {(people == 1 ? "person" : "people")}.",
                month);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Van daily report email failed. Schedule={ScheduleName} (#{ScheduleId}), Day={Day:yyyy-MM-dd}", schedule.Name, schedule.Id, day);
            return Fail(ex is OperationCanceledException or TimeoutException
                ? "The report took too long to read from the server. It will be tried again."
                : $"It could not be sent: {ex.Message}");
        }
    }

    /// <summary>The management report opened on the day's view of the day carried.</summary>
    private string DayLink(DateTime fromDate, DateTime toDate, DateTime day)
    {
        var baseUrl = emailSettings.Value.ApplicationUrl?.TrimEnd('/');
        return string.IsNullOrWhiteSpace(baseUrl)
            ? string.Empty
            : $"{baseUrl}{VanReportLinks.Management(fromDate, toDate)}&view=daily&day={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
    }

    /// <summary>"Van sales daily report – Mon 7 Dec 2026".</summary>
    internal static string DailySubject(VanDailyTargetsReport report) =>
        $"Van sales daily report – {report.Day.ToString("ddd d MMM yyyy", Us)}" +
        (report.TrucksReporting == 0 ? ", no truck reported" : string.Empty);

    /// <summary>"VanSalesDailyReport_20261208.xlsx": the day carried, as the month-end workbook names its period.</summary>
    internal static string DailyWorkbookName(VanDailyTargetsReport report) =>
        $"VanSalesDailyReport_{report.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.xlsx";

    /// <summary>
    /// The day as management asked for it, in their order — time out, CCR, PCR, time in, customers (on the route,
    /// planned, visited, added), sales
    /// against the daily target, sales to date against the target to date, kilometres — in the inline styles
    /// mail clients keep.
    /// <paramref name="workbook"/> names the workbook attached, if one is.
    /// </summary>
    internal static string DailyBody(
        VanDailyTargetsReport report,
        VanManagementReportEmailSchedule schedule,
        IReadOnlyList<string> notes,
        string link,
        string? workbook = null)
    {
        var fleet = report.Fleet;
        var dayLong = report.Day.ToString("dddd d MMMM yyyy", Us);
        var dayShort = report.Day.ToString("ddd d MMM", Us);
        var monthName = report.Month.ToString("MMMM", Us);
        var html = new StringBuilder();

        html.Append("""
            <div style="font-family: Segoe UI, Arial, sans-serif; color: #1f2933; max-width: 980px;">
            """);
        html.Append($"""
            <h2 style="margin: 0 0 4px; font-size: 20px; color: #263b56;">Van sales daily report · {E(dayLong)}</h2>
            <p style="margin: 0 0 16px; color: #52606d; font-size: 13px;">
            """);
        html.Append(report.TrucksReporting == 0
            ? $"No truck reported on {E(dayLong)}. "
            : $"{report.TrucksReporting:N0} of {report.Trucks.Count:N0} trucks reported");
        if (report.TrucksReporting > 0 && fleet.Kilometres is { } km)
        {
            html.Append($" · {km:N0} km driven");
        }

        if (report.TrucksReporting > 0)
        {
            // Only counts and fixed words, so nothing to encode.
            html.Append($" · {CustomersLine(fleet)}");
        }

        html.Append(report.TrucksReporting > 0 ? " · " : string.Empty);
        html.Append("<b>amounts in US$ before VAT</b></p>");

        foreach (var note in notes)
        {
            html.Append($"""
                <p style="margin: 0 0 12px; padding: 10px 12px; background: #fff4e5; border-left: 3px solid #e65100; font-size: 13px;">{E(note)}</p>
                """);
        }

        var behind = fleet.BehindTargetToDate;
        DailyTiles(html, E(dayLong),
        [
            (Money(fleet.Sales), "Sales"),
            (Money(fleet.DailyTarget), report.IsWorkingDay ? "Daily target" : "Daily target · none on Saturdays"),
            (Percent(fleet.DailyTargetMet), "Daily target met"),
            (Percent(fleet.CallComplianceRate), "CCR"),
            (Percent(fleet.ProductiveCallRate), "PCR")
        ]);
        DailyTiles(html, $"{E(monthName)} to {E(dayShort)} · cumulative",
        [
            (Money(fleet.SalesToDate), "Sales to date"),
            (Money(fleet.TargetToDate), "Target to date"),
            (Percent(fleet.TargetToDateMet), "Target to date met"),
            (Money(behind is { } gap ? Math.Abs(gap) : null), behind is < 0 ? "Ahead of target to date" : "Behind target to date"),
            (Money(fleet.MonthTarget), $"{monthName} target")
        ]);

        const string Th = "padding: 6px 6px; text-align: right; font-weight: 600;";
        const string Td = "padding: 6px 6px; border-bottom: 1px solid #e4e7eb; text-align: right; white-space: nowrap;";
        html.Append($"""
            <table style="border-collapse: collapse; width: 100%; font-size: 12px; margin-top: 6px;">
                <thead>
                    <tr style="background: #263b56; color: #fff;">
                        <th rowspan="2" style="padding: 6px; text-align: left; vertical-align: bottom;">Truck</th>
                        <th colspan="4" style="padding: 6px; text-align: center; border-left: 1px solid #3e5675;">{E(dayShort)}</th>
                        <th colspan="4" style="padding: 6px; text-align: center; border-left: 1px solid #3e5675;">Customers</th>
                        <th colspan="3" style="padding: 6px; text-align: center; border-left: 1px solid #3e5675;">Sales vs daily target</th>
                        <th colspan="3" style="padding: 6px; text-align: center; border-left: 1px solid #3e5675;">Cumulative sales vs target</th>
                        <th rowspan="2" style="{Th} vertical-align: bottom; border-left: 1px solid #3e5675;">Km</th>
                    </tr>
                    <tr style="background: #34506f; color: #fff;">
                        <th style="{Th} border-left: 1px solid #3e5675;">Time out</th>
                        <th style="{Th}">CCR</th>
                        <th style="{Th}">PCR</th>
                        <th style="{Th}">Time in</th>
                        <th style="{Th} border-left: 1px solid #3e5675;">Route</th>
                        <th style="{Th}">Planned</th>
                        <th style="{Th}">Visited</th>
                        <th style="{Th}">New</th>
                        <th style="{Th} border-left: 1px solid #3e5675;">Sales</th>
                        <th style="{Th}">Target</th>
                        <th style="{Th}">Met</th>
                        <th style="{Th} border-left: 1px solid #3e5675;">Sales</th>
                        <th style="{Th}">Target</th>
                        <th style="{Th}">Met</th>
                    </tr>
                </thead>
                <tbody>
            """);

        foreach (var (truck, index) in report.Trucks.Select((truck, index) => (truck, index)))
        {
            var shade = index % 2 == 1 ? " background: #f5f7fa;" : string.Empty;
            var quiet = truck.Reported ? string.Empty : " color: #829ab1;";
            html.Append($"""<tr style="{shade}{quiet}"><td style="{Td} text-align: left; white-space: normal;">{E(truck.Name)}</td>""");

            if (truck.Reported)
            {
                html.Append($"""
                    <td style="{Td}">{Clock(truck.CheckOut)}</td>
                    <td style="{Td}">{Percent(truck.CallComplianceRate)}</td>
                    <td style="{Td}">{Percent(truck.ProductiveCallRate)}</td>
                    <td style="{Td}">{CheckIn(truck)}</td>
                    """);
            }
            else
            {
                // A working day owes a report; a Saturday a truck did not go out on is only a quiet day.
                var why = report.IsWorkingDay ? "not reported" : "did not go out";
                html.Append($"""<td colspan="4" style="{Td} text-align: center; font-style: italic;">{why}</td>""");
            }

            html.Append($"""
                <td style="{Td}">{Count(truck.RouteCustomers)}</td>
                <td style="{Td}">{Count(truck.PlannedCustomers)}</td>
                <td style="{Td}">{Visited(truck)}</td>
                <td style="{Td}">{Added(truck)}</td>
                <td style="{Td}">{Money(truck.Sales)}</td>
                <td style="{Td}">{Money(truck.DailyTarget)}</td>
                <td style="{Td} font-weight: 600; color: {AchievedColour(truck.DailyTargetMet)};">{Percent(truck.DailyTargetMet)}</td>
                <td style="{Td}">{Money(truck.SalesToDate)}</td>
                <td style="{Td}">{Money(truck.TargetToDate)}</td>
                <td style="{Td} font-weight: 600; color: {AchievedColour(truck.TargetToDateMet)};">{Percent(truck.TargetToDateMet)}</td>
                <td style="{Td}">{Mileage(truck)}</td>
                </tr>
                """);
        }

        const string Tf = "padding: 7px 6px; text-align: right; white-space: nowrap;";
        html.Append($"""
                    <tr style="background: #e8eef5; font-weight: 700;">
                        <td style="padding: 7px 6px;">All trucks</td>
                        <td style="{Tf}"></td>
                        <td style="{Tf}">{Percent(fleet.CallComplianceRate)}</td>
                        <td style="{Tf}">{Percent(fleet.ProductiveCallRate)}</td>
                        <td style="{Tf}"></td>
                        <td style="{Tf}">{Count(fleet.RouteCustomers)}</td>
                        <td style="{Tf}">{Count(fleet.PlannedCustomers)}</td>
                        <td style="{Tf}">{Count(fleet.CustomersVisited)}</td>
                        <td style="{Tf}">{Count(fleet.NewCustomers)}</td>
                        <td style="{Tf}">{Money(fleet.Sales)}</td>
                        <td style="{Tf}">{Money(fleet.DailyTarget)}</td>
                        <td style="{Tf}">{Percent(fleet.DailyTargetMet)}</td>
                        <td style="{Tf}">{Money(fleet.SalesToDate)}</td>
                        <td style="{Tf}">{Money(fleet.TargetToDate)}</td>
                        <td style="{Tf}">{Percent(fleet.TargetToDateMet)}</td>
                        <td style="{Tf}">{(fleet.Kilometres is { } total ? total.ToString("N0", Us) : "—")}</td>
                    </tr>
                </tbody>
            </table>
            """);

        if (!string.IsNullOrEmpty(workbook))
        {
            html.Append($"""
                <p style="margin: 14px 0 0; color: #52606d; font-size: 13px;">
                    The same figures are in the attached workbook, {E(workbook)}, with each truck day by day this month and every truck-day behind them.
                </p>
                """);
        }

        if (!string.IsNullOrEmpty(link))
        {
            html.Append($"""
                <p style="margin: 20px 0;">
                    <a href="{E(link)}" style="display: inline-block; padding: 10px 18px; background: #263b56; color: #fff; text-decoration: none; border-radius: 6px; font-size: 14px;">Open the day in the management report</a>
                </p>
                """);
        }

        var rate = VanManagementReport.RateText(report.TargetVatRate);
        var span = report.Day.Day == 1
            ? $"on {report.Day.ToString("d MMMM", Us)}"
            : $"from 1 to {report.Day.ToString("d MMMM", Us)}";
        html.Append($"""
            <p style="margin: 16px 0 4px; color: #52606d; font-size: 12px; line-height: 1.5;">
                Time out is when the truck's first Start Day was tapped and time in its last End Day, CAT; a day closed on a later date has no time in.
                Route is every active customer on the truck's list. Planned is the customers planned for the day: the truck's round for that weekday,
                or its whole list where it has no round. Visited is the existing customers the truck checked into on the handset, and new is the
                customers its reps added that day, so no customer is in both.
                CCR is the customers visited that day as a percentage of the customers planned; a customer visited who was not on the day's plan
                is still in Visited but not in the CCR, so the CCR cannot pass 100%. PCR is the calls that ended in a sale over the calls made.
                A new customer is in neither rate on the day it is added, and counts in both from its next round.
                The daily target is each truck's target for a Monday to Friday, and Saturdays have none; the target to date is those
                targets added up over the {report.WorkingDaysToDay:N0} working day{(report.WorkingDaysToDay == 1 ? string.Empty : "s")} {E(span)}.
                Km is the closing odometer less the opening one.
                All amounts are US dollars before VAT: sales are each invoice less its own VAT, and targets, which are entered with VAT,
                are taken back at the standard {E(rate)} rate.
            </p>
            <p style="margin: 0; color: #829ab1; font-size: 12px;">
                Sent by the schedule “{E(schedule.Name)}”: {E(VanManagementReportEmailCalendar.Describe(schedule))}.
                Change it under Settings → Email Reports.
            </p>
            </div>
            """);

        return html.ToString();
    }

    private static void DailyTiles(StringBuilder html, string caption, (string Value, string Label)[] cells)
    {
        html.Append($"""
            <div style="margin: 4px 0 2px; font-size: 12px; font-weight: 600; letter-spacing: .04em; text-transform: uppercase; color: #486581;">{caption}</div>
            <table role="presentation" style="border-collapse: separate; border-spacing: 6px; width: 100%; margin: 0 -6px 10px;"><tr>
            """);
        foreach (var (value, label) in cells)
        {
            html.Append($"""
                <td style="width: 20%; padding: 10px 12px; border: 1px solid #d9e2ec; border-radius: 6px; vertical-align: top;">
                    <div style="font-size: 19px; font-weight: 600; color: #102a43;">{E(value)}</div>
                    <div style="margin-top: 4px; font-size: 11px; letter-spacing: .04em; text-transform: uppercase; color: #627d98;">{E(label)}</div>
                </td>
                """);
        }

        html.Append("</tr></table>");
    }

    private static string Clock(DateTime? time) => time is { } value ? value.ToString("HH:mm", Us) : "—";

    private static string CheckIn(VanDailyTargetsLine truck)
    {
        if (truck.ClosedLate)
        {
            return """<span style="color: #e65100;">closed late</span>""";
        }

        if (truck.CheckIn is { } back)
        {
            return Clock(back);
        }

        return truck.CheckOut is null ? "—" : """<span style="color: #e65100;">not closed</span>""";
    }

    /// <summary>"33 customers visited · 3 new customers added", for the line under the heading.</summary>
    internal static string CustomersLine(VanDailyTargetsLine fleet) =>
        $"{fleet.CustomersVisited.ToString("N0", Us)} customer{(fleet.CustomersVisited == 1 ? string.Empty : "s")} visited · " +
        (fleet.NewCustomers == 0
            ? "no new customers added"
            : $"{fleet.NewCustomers.ToString("N0", Us)} new customer{(fleet.NewCustomers == 1 ? string.Empty : "s")} added");

    /// <summary>A dash for a truck that did not go out, as its CCR and PCR are; else the count, nought included.</summary>
    private static string Visited(VanDailyTargetsLine truck) =>
        Count(truck.Reported || truck.CustomersVisited > 0 ? truck.CustomersVisited : null);

    /// <summary>A customer can be added on a day the truck has nothing else on, so one is shown even then.</summary>
    private static string Added(VanDailyTargetsLine truck) =>
        Count(truck.Reported || truck.NewCustomers > 0 ? truck.NewCustomers : null);

    private static string Mileage(VanDailyTargetsLine truck)
    {
        var km = truck.Kilometres is { } value ? value.ToString("N0", Us) : "—";
        return truck.MileageNeedsReview
            ? $"""{km} <span style="color: #e65100;">check odometer</span>"""
            : km;
    }
}
