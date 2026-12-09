using System.Globalization;
using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// Works the tracker out for the day or month and mails it, with its workbook, to each recipient in turn.
/// </summary>
/// <remarks>
/// <para>
/// One message per recipient, as the other management emails, so one bad address does not cost everyone
/// else their copy and the result says exactly who did not get it.
/// </para>
/// <para>
/// A scheduled send remembers the day it last sent for. The job runs every morning, so a morning the
/// server was down is caught up the next — for <see cref="CatchUpDays"/> days — and the daily email goes
/// out for yesterday only, so a missed day is not sent late as if it were news. When the monthly report is
/// on, the daily email for a month's last day is not sent: the final report on the 1st is those figures.
/// </para>
/// </remarks>
public sealed class SendSalesTrackerEmailHandler(
    ApplicationDbContext db,
    IMediator mediator,
    IEmailService emailService,
    IAuditService auditService,
    ILogger<SendSalesTrackerEmailHandler> logger,
    TimeProvider? clock = null)
    : IRequestHandler<SendSalesTrackerEmailCommand, ErrorOr<SalesTrackerEmailResult>>
{
    /// <summary>How many days after a month ends its missed final report may still go out.</summary>
    public const int CatchUpDays = 3;

    public async Task<ErrorOr<SalesTrackerEmailResult>> Handle(SendSalesTrackerEmailCommand request, CancellationToken cancellationToken)
    {
        if (!SalesTrackerEmailCadence.IsKnown(request.Cadence))
        {
            return Errors.SalesTracker.UnknownCadence(request.Cadence);
        }

        var today = AuditService.ToCAT((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime).Date;
        var asOf = SalesTrackerEmailCadence.AsOf(request.Cadence, request.Scheduled ? null : request.AsOf, today);
        if (asOf > today)
        {
            return Errors.SalesTracker.FutureDay;
        }

        var schedule = await GetSalesTrackerEmailScheduleHandler.LoadAsync(db, cancellationToken);
        if (request.Scheduled && WhyNot(request.Cadence, schedule, today, asOf) is { } reason)
        {
            logger.LogInformation("Sales tracker {Cadence} email for {AsOf:yyyy-MM-dd} not sent: {Reason}", request.Cadence, asOf, reason);
            return new SalesTrackerEmailResult(request.Cadence, asOf, [], [], true, reason);
        }

        var recipients = !request.Scheduled && request.Recipients is { Count: > 0 } named
            ? SalesTrackerEmailKeys.Addresses(string.Join(',', named))
            : schedule.Recipients;
        if (recipients.Count == 0)
        {
            return Errors.SalesTracker.NoRecipients;
        }

        var tracker = await mediator.Send(new GetSalesTrackerQuery(asOf), cancellationToken);
        if (tracker.IsError)
        {
            return tracker.Errors;
        }

        var figures = tracker.Value;
        var title = SalesTrackerEmailCadence.Title(request.Cadence, figures.IsFinal);
        var subject = Subject(request.Cadence, figures);
        var body = SalesTrackerEmailBody.Build(figures, title, AuditService.ToCAT(figures.GeneratedAtUtc));
        var attachment = new List<(byte[] content, string fileName, string mimeType)>
        {
            (SalesTrackerWorkbook.Build(figures), SalesTrackerWorkbook.FileName(figures), SalesTrackerWorkbook.ContentType)
        };

        var sent = new List<string>();
        var failed = new List<string>();
        foreach (var recipient in recipients)
        {
            var delivered = await emailService.SendEmailAsync(recipient, subject, body, attachment, null, cancellationToken);
            (delivered ? sent : failed).Add(recipient);
        }

        if (request.Scheduled && sent.Count > 0)
        {
            await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.LastSent(request.Cadence), "date", SalesTrackerEmailKeys.DateValue(asOf),
                $"The last day the {request.Cadence} sales tracker email was sent for.", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        await AuditAsync(request, asOf, sent, failed);

        if (sent.Count == 0)
        {
            logger.LogWarning("Sales tracker {Cadence} email for {AsOf:yyyy-MM-dd} reached nobody: {Failed}", request.Cadence, asOf, string.Join(", ", failed));
            return Errors.SalesTracker.EmailDisabled;
        }

        logger.LogInformation("Sales tracker {Cadence} email for {AsOf:yyyy-MM-dd} sent to {Sent}; failed {Failed}",
            request.Cadence, asOf, sent.Count, failed.Count);
        return new SalesTrackerEmailResult(request.Cadence, asOf, sent, failed, false, null);
    }

    /// <summary>Why a scheduled send should not go out, or null when it should.</summary>
    internal static string? WhyNot(string cadence, SalesTrackerEmailSchedule schedule, DateTime today, DateTime asOf)
    {
        var (enabled, lastSent) = cadence == SalesTrackerEmailCadence.Daily
            ? (schedule.DailyEnabled, schedule.LastDailySentFor)
            : (schedule.MonthlyEnabled, schedule.LastMonthlySentFor);

        if (!enabled)
        {
            return $"the {cadence} email is switched off";
        }

        if (lastSent == asOf)
        {
            return "it has already been sent";
        }

        if (cadence == SalesTrackerEmailCadence.Monthly)
        {
            return asOf.AddDays(1) != SalesTrackerCalendar.MonthOf(asOf).AddMonths(1)
                ? "the month is not over"
                : (today - asOf).Days > CatchUpDays ? $"the month ended more than {CatchUpDays} days ago" : null;
        }

        if (asOf != today.AddDays(-1))
        {
            return "a daily email only goes out for yesterday";
        }

        return schedule.MonthlyEnabled && asOf.AddDays(1).Day == 1
            ? "the final monthly report covers the month's last day"
            : null;
    }

    private static string Subject(string cadence, SalesTrackerReport tracker)
    {
        var achieved = tracker.GrandTotal.MonthAchievedPercent is { } percent
            ? $" · {percent.ToString("0.0", CultureInfo.InvariantCulture)}% of {tracker.Month.ToString("MMMM", CultureInfo.InvariantCulture)}'s target"
            : string.Empty;

        return cadence == SalesTrackerEmailCadence.Monthly
            ? $"{SalesTrackerEmailCadence.Title(cadence, tracker.IsFinal)}: {tracker.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture)}{achieved}"
            : $"Daily sales tracker: {tracker.AsOf.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)}{achieved}";
    }

    private async Task AuditAsync(SendSalesTrackerEmailCommand request, DateTime asOf, List<string> sent, List<string> failed)
    {
        try
        {
            await auditService.LogAsync(
                AuditActions.SendSalesTrackerEmail,
                "SalesTrackerEmail",
                $"{request.Cadence}:{asOf:yyyy-MM-dd}",
                $"{SalesTrackerEmailCadence.Title(request.Cadence, true)} for {asOf:yyyy-MM-dd} "
                    + (request.Scheduled ? "sent on schedule" : $"sent by {request.CallerName ?? "an admin"}")
                    + $" to {(sent.Count == 0 ? "nobody" : string.Join(", ", sent))}"
                    + (failed.Count == 0 ? string.Empty : $"; not delivered to {string.Join(", ", failed)}"),
                sent.Count > 0,
                sent.Count > 0 ? null : "No recipient accepted the email.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the sales tracker email send");
        }
    }
}
