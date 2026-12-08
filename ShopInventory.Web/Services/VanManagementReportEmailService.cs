using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.ReportProductGroups;
using ShopInventory.Web.Features.ReportProductGroups.Queries.GetReportProductGroups;
using ShopInventory.Web.Features.Reports.MonthOnMonth;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>What became of one management report email.</summary>
/// <param name="Success">Whether it went out.</param>
/// <param name="Message">A sentence for the office, as written; on a failure the whole explanation.</param>
/// <param name="Month">The first of the month it carried, or would have.</param>
public sealed record VanManagementReportEmailResult(bool Success, string Message, DateTime Month);

/// <summary>Emails the van sales management report, or its daily targets, as a schedule would send it.</summary>
public interface IVanManagementReportEmailService
{
    /// <summary>
    /// Sends what the schedule's <see cref="VanManagementReportEmailSchedule.Report"/> names to its recipients.
    /// The management report builds the month <paramref name="sendLocal"/> calls for (see
    /// <see cref="VanManagementReportEmailCalendar.MonthReported"/>) exactly as the page does, and mails the
    /// headline, the insights and the ranked trucks with the page's workbook attached. The daily targets email
    /// carries the day <see cref="VanManagementReportEmailCalendar.DayReported"/> names: each truck's PCR, CCR
    /// and daily target, and its target to date, with no attachment. Used by "Send now" and by the background job.
    /// </summary>
    Task<VanManagementReportEmailResult> SendAsync(
        VanManagementReportEmailSchedule schedule,
        DateTime sendLocal,
        string triggeredBy,
        CancellationToken cancellationToken = default);
}

public sealed partial class VanManagementReportEmailService(
    IVanSalesReportService vanSalesReports,
    IMediator mediator,
    IMasterDataCacheService masterDataCache,
    IReportExportService exportService,
    IEmailService emailService,
    IOptions<EmailSettings> emailSettings,
    ILogger<VanManagementReportEmailService> logger) : IVanManagementReportEmailService
{
    private const string ExcelContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public Task<VanManagementReportEmailResult> SendAsync(
        VanManagementReportEmailSchedule schedule,
        DateTime sendLocal,
        string triggeredBy,
        CancellationToken cancellationToken = default) =>
        VanManagementReportEmailCalendar.ParseReport(schedule.Report) == VanManagementReportEmailReport.DailyTargets
            ? SendDailyTargetsAsync(schedule, sendLocal, triggeredBy, cancellationToken)
            : SendManagementReportAsync(schedule, sendLocal, triggeredBy, cancellationToken);

    private async Task<VanManagementReportEmailResult> SendManagementReportAsync(
        VanManagementReportEmailSchedule schedule,
        DateTime sendLocal,
        string triggeredBy,
        CancellationToken cancellationToken)
    {
        var frequency = VanManagementReportEmailCalendar.ParseFrequency(schedule.Frequency);
        var month = VanManagementReportEmailCalendar.MonthReported(frequency, sendLocal);
        var fromDate = month;
        var toDate = month.AddMonths(1).AddDays(-1);
        var to = EmailRecipientParser.Parse(schedule.ToRecipients);
        var cc = EmailRecipientParser.Parse(schedule.CcRecipients);
        var elapsed = Stopwatch.StartNew();

        VanManagementReportEmailResult Fail(string message)
        {
            logger.LogWarning(
                "Van management report email for {Month:yyyy-MM} not sent. Schedule={ScheduleName} (#{ScheduleId}), TriggeredBy={TriggeredBy}, ElapsedMs={ElapsedMs}: {Reason}",
                month, schedule.Name, schedule.Id, triggeredBy, elapsed.ElapsedMilliseconds, message);
            return new VanManagementReportEmailResult(false, message, month);
        }

        if (to.Count == 0)
        {
            return Fail("Add at least one To address that is a valid email address.");
        }

        try
        {
            var notes = new List<string>();

            ReportProductGroupDto? group = null;
            MonthOnMonthItemMaster? itemMaster = null;
            if (schedule.ProductGroupId is { } groupId)
            {
                var groups = await mediator.Send(new GetReportProductGroupsQuery(IncludeInactive: false), cancellationToken);
                if (groups.IsError)
                {
                    return Fail($"The product groups could not be read: {groups.FirstError.Description}");
                }

                group = groups.Value.FirstOrDefault(candidate => candidate.Id == groupId && candidate.IsActive);
                if (group is null)
                {
                    notes.Add("The product group this schedule counts has been deleted or switched off under Reports, so no product group is counted. Choose another on the schedule.");
                }
                else if (VanManagementReportInputs.NeedsItemMaster([group]))
                {
                    itemMaster = await mediator.Send(new GetMonthOnMonthItemMasterQuery(), cancellationToken);
                }
            }

            var truckTask = vanSalesReports.GetDailyTruckReportBeforeVatAsync(fromDate, toDate, cancellationToken);
            var extrasTask = vanSalesReports.GetManagementExtrasAsync(
                fromDate, toDate, VanManagementReportInputs.ItemCodesOf(group, itemMaster), cancellationToken);

            var truckResult = await truckTask;
            var extrasResult = await extrasTask;

            if (truckResult.Value is not { } truck)
            {
                return Fail($"The daily truck report could not be read: {truckResult.Error}");
            }

            if (truck.Trucks.Count == 0)
            {
                return Fail("There are no live selling routes to report on. Add them under Van Sales, Routes.");
            }

            // As on the page: without these the product group and breakages are empty, and the email says why.
            if (extrasResult.Error is { } extrasFailure)
            {
                notes.Add($"The product units and breakages could not be read, so those parts of the workbook are empty: {extrasFailure}");
            }

            await NameTrucksAsync(truck, notes, cancellationToken);

            var report = VanManagementReportBuilder.Build(truck, extrasResult.Value, group?.Name);
            var workbook = exportService.ExportVanManagementReportToExcel(
                report, report.ReportDate, VanManagementReportBuilder.WeekOf(report, null)?.Start);
            var fileName = $"VanSalesManagementReport_{fromDate:yyyyMMdd}-{toDate:yyyyMMdd}.xlsx";
            var closed = sendLocal.Date > toDate;
            var subject = Subject(report, closed);
            var body = Body(report, schedule, closed, notes, ReportLink(fromDate, toDate, group?.Id));

            var sent = await emailService.SendEmailWithDiagnosticsAsync(
                to,
                cc,
                subject,
                body,
                attachments: [new EmailAttachmentContent(fileName, ExcelContentType, workbook)],
                cancellationToken: cancellationToken);

            if (!sent.Success)
            {
                var stage = string.IsNullOrWhiteSpace(sent.FailureStage) ? string.Empty : $" ({sent.FailureStage})";
                return Fail($"The email server would not send it{stage}: {sent.FailureMessage ?? "no reason given"}");
            }

            logger.LogInformation(
                "Van management report for {Month:yyyy-MM} emailed to {Recipients} (cc {CcCount}). Schedule={ScheduleName} (#{ScheduleId}), TriggeredBy={TriggeredBy}, ReportDate={ReportDate:yyyy-MM-dd}, Sales={Sales}, WorkbookBytes={WorkbookBytes}, ElapsedMs={ElapsedMs}",
                month, string.Join(", ", to), cc.Count, schedule.Name, schedule.Id, triggeredBy,
                report.ReportDate, report.Total.Sales, workbook.LongLength, elapsed.ElapsedMilliseconds);

            var people = to.Count + cc.Count;
            return new VanManagementReportEmailResult(
                true,
                $"{month.ToString("MMMM yyyy", Us)} sent to {people} {(people == 1 ? "person" : "people")}.",
                month);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Van management report email failed. Schedule={ScheduleName} (#{ScheduleId}), Month={Month:yyyy-MM}", schedule.Name, schedule.Id, month);
            return Fail(ex is OperationCanceledException or TimeoutException
                ? "The report took too long to read from the server. It will be tried again."
                : $"It could not be sent: {ex.Message}");
        }
    }

    /// <summary>
    /// Names the trucks by their SAP business partners, as the page does. Without the names they keep their
    /// route names and the email says why.
    /// </summary>
    private async Task NameTrucksAsync(VanDailyTruckReportResponse truck, List<string> notes, CancellationToken cancellationToken)
    {
        try
        {
            var partners = await masterDataCache.GetBusinessPartnersAsync(includeInactive: true, cancellationToken: cancellationToken);
            VanManagementReportBuilder.NameTrucksByBusinessPartner(truck, VanManagementReportInputs.PartnerNames(partners));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "SAP business partner names could not be read for the van management report email; trucks keep their route names.");
            notes.Add("SAP business partner names could not be read, so trucks show their route names.");
        }
    }

    /// <summary>"Van sales management report – December 2026 to 14 Dec", or "– November 2026, month closed".</summary>
    internal static string Subject(VanManagementReport report, bool closed)
    {
        var month = report.Month.ToString("MMMM yyyy", Us);

        if (closed)
        {
            return $"Van sales management report – {month}, month closed";
        }

        return report.Truck.Days.Any(day => day.HasActivity)
            ? $"Van sales management report – {month} to {report.ReportDate.ToString("d MMM", Us)}"
            : $"Van sales management report – {month}, nothing reported yet";
    }

    private string ReportLink(DateTime fromDate, DateTime toDate, int? groupId)
    {
        var baseUrl = emailSettings.Value.ApplicationUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }

        var link = baseUrl + VanReportLinks.Management(fromDate, toDate);
        return groupId is { } id ? $"{link}&group={id.ToString(CultureInfo.InvariantCulture)}" : link;
    }

    /// <summary>
    /// The page's headline, insights and ranked trucks, in the inline styles mail clients keep. Everything
    /// else is in the workbook, which is the page's own export.
    /// </summary>
    internal static string Body(
        VanManagementReport report,
        VanManagementReportEmailSchedule schedule,
        bool closed,
        IReadOnlyList<string> notes,
        string link)
    {
        var total = report.Total;
        var html = new StringBuilder();
        var reported = report.Truck.Days.Any(day => day.HasActivity);

        html.Append("""
            <div style="font-family: Segoe UI, Arial, sans-serif; color: #1f2933; max-width: 820px;">
            """);
        html.Append($"""
            <h2 style="margin: 0 0 4px; font-size: 20px; color: #263b56;">Van sales management report · {E(report.Month.ToString("MMMM yyyy", Us))}</h2>
            <p style="margin: 0 0 16px; color: #52606d; font-size: 13px;">
            """);
        html.Append(closed
            ? "The month closed. "
            : reported
                ? $"Reporting through <b>{E(report.ReportDate.ToString("d MMMM yyyy", Us))}</b>. "
                : "No truck has reported this month yet. ");
        html.Append($"{report.Trucks.Count:N0} trucks · {report.Routes.SalesRecords:N0} truck-days reported · {total.SalesCount:N0} invoices");
        if (!string.IsNullOrWhiteSpace(report.ProductGroupName))
        {
            html.Append($" · product group counted: {E(report.ProductGroupName)}");
        }

        html.Append(" · <b>amounts in US$ before VAT</b></p>");

        foreach (var note in notes)
        {
            html.Append($"""
                <p style="margin: 0 0 12px; padding: 10px 12px; background: #fff4e5; border-left: 3px solid #e65100; font-size: 13px;">{E(note)}</p>
                """);
        }

        var cells = new (string Value, string Label)[]
        {
            (Money(total.Sales), "Van sales to date"),
            (Money(total.PeriodTarget), "Month target"),
            (Percent(total.TargetAchieved), "Target achieved"),
            (Money(total.BalanceToTarget), "Gap to target"),
            (Money(report.DailyRunRate), $"Daily run-rate · {report.WorkingDaysToReportDate} working days"),
            (Money(report.RequiredPerRemainingDay), "Needed per day left"),
            (Count(total.CustomersVisited), "Customers checked into"),
            (Money(report.Payments.AccountSales), "Account sales, not in van sales")
        };

        html.Append("""<table role="presentation" style="border-collapse: separate; border-spacing: 6px; width: 100%; margin: 0 -6px 14px;">""");
        foreach (var row in cells.Chunk(4))
        {
            html.Append("<tr>");
            foreach (var (value, label) in row)
            {
                html.Append($"""
                    <td style="width: 25%; padding: 12px; border: 1px solid #d9e2ec; border-radius: 6px; vertical-align: top;">
                        <div style="font-size: 20px; font-weight: 600; color: #102a43;">{E(value)}</div>
                        <div style="margin-top: 4px; font-size: 11px; letter-spacing: .04em; text-transform: uppercase; color: #627d98;">{E(label)}</div>
                    </td>
                    """);
            }

            html.Append("</tr>");
        }

        html.Append("</table>");

        if (report.Insights.Count > 0)
        {
            html.Append("""<h3 style="margin: 18px 0 8px; font-size: 15px; color: #263b56;">Insights</h3><ol style="margin: 0; padding-left: 20px;">""");
            foreach (var insight in report.Insights)
            {
                html.Append($"""
                    <li style="margin: 0 0 10px;">
                        <div style="font-weight: 600; font-size: 13px; text-transform: uppercase; letter-spacing: .03em;">{E(insight.Title)}</div>
                        <div style="font-size: 14px; line-height: 1.45;">{E(insight.Body)}</div>
                    </li>
                    """);
            }

            html.Append("</ol>");
        }

        html.Append("""
            <h3 style="margin: 18px 0 8px; font-size: 15px; color: #263b56;">Trucks ranked by sales</h3>
            <table style="border-collapse: collapse; width: 100%; font-size: 13px;">
                <thead>
                    <tr style="background: #263b56; color: #fff;">
                        <th style="padding: 8px; text-align: right;">#</th>
                        <th style="padding: 8px; text-align: left;">Truck</th>
                        <th style="padding: 8px; text-align: right;">Van sales</th>
                        <th style="padding: 8px; text-align: right;">Target achieved</th>
                        <th style="padding: 8px; text-align: right;">Sales / km</th>
                        <th style="padding: 8px; text-align: right;">PCR</th>
                        <th style="padding: 8px; text-align: right;">Average order</th>
                    </tr>
                </thead>
                <tbody>
            """);

        foreach (var (truck, index) in report.Ranked.Select((truck, index) => (truck, index)))
        {
            var shade = index % 2 == 1 ? " background: #f5f7fa;" : string.Empty;
            html.Append($"""
                <tr style="{shade}">
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right;">{index + 1}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb;">{E(truck.RouteName)}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right;">{Cents(truck.Sales)}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right; color: {AchievedColour(truck.TargetAchieved)}; font-weight: 600;">{Percent(truck.TargetAchieved)}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right;">{Cents(truck.SalesPerKilometre)}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right;">{Percent(truck.ProductiveCallRate)}</td>
                    <td style="padding: 7px 8px; border-bottom: 1px solid #e4e7eb; text-align: right;">{Cents(truck.AverageOrderValue)}</td>
                </tr>
                """);
        }

        html.Append($"""
                    <tr style="background: #e8eef5; font-weight: 700;">
                        <td style="padding: 8px;"></td>
                        <td style="padding: 8px;">All trucks</td>
                        <td style="padding: 8px; text-align: right;">{Cents(total.Sales)}</td>
                        <td style="padding: 8px; text-align: right;">{Percent(total.TargetAchieved)}</td>
                        <td style="padding: 8px; text-align: right;">{Cents(total.SalesPerKilometre)}</td>
                        <td style="padding: 8px; text-align: right;">{Percent(total.ProductiveCallRate)}</td>
                        <td style="padding: 8px; text-align: right;">{Cents(total.AverageOrderValue)}</td>
                    </tr>
                </tbody>
            </table>
            """);

        if (!string.IsNullOrEmpty(link))
        {
            html.Append($"""
                <p style="margin: 20px 0;">
                    <a href="{E(link)}" style="display: inline-block; padding: 10px 18px; background: #263b56; color: #fff; text-decoration: none; border-radius: 6px; font-size: 14px;">Open the report</a>
                </p>
                """);
        }

        html.Append($"""
            <p style="margin: 16px 0 4px; color: #52606d; font-size: 12px; line-height: 1.5;">
                The whole report — management overview, daily and weekly views, route ranking, product group and breakages — is in the attached workbook.
                {E(report.AmountsNote)} Van sales include Ecocash; account sales are shown on their own and are not in van sales.
            </p>
            <p style="margin: 0; color: #829ab1; font-size: 12px;">
                Sent by the schedule “{E(schedule.Name)}”: {E(VanManagementReportEmailCalendar.Describe(schedule))}.
                Change it under Settings → Email Reports.
            </p>
            </div>
            """);

        return html.ToString();
    }

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Money(decimal? amount) => amount is { } value ? value.ToString("$#,##0", Us) : "—";

    private static string Cents(decimal? amount) => amount is { } value ? value.ToString("$#,##0.00", Us) : "—";

    private static string Percent(double? rate) => rate is { } value ? value.ToString("P1", Us) : "—";

    private static string Count(int? count) => count is { } value ? value.ToString("N0", Us) : "—";

    /// <summary>The page's achievement tones (<c>AchievedTone</c>) as colours a mail client keeps.</summary>
    private static string AchievedColour(double? rate) => rate switch
    {
        null => "#829ab1",
        >= 1 => "#2e7d32",
        >= 0.5 => "#1565c0",
        >= 0.35 => "#e65100",
        _ => "#c62828"
    };
}
