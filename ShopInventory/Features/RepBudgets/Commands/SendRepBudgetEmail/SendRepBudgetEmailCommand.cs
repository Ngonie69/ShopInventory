using System.Globalization;
using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;

/// <summary>
/// Emails the budget report for the month to <paramref name="AsOf"/>: every rep to management, and each rep's
/// own chains to that rep when the schedule says so.
/// </summary>
/// <param name="Scheduled">The 08:00 pass: yesterday, only when switched on and not already sent.</param>
/// <param name="AsOf">The day to report to; yesterday when not given. A scheduled send always reports yesterday.</param>
/// <param name="Recipients">Send the whole report to these instead of the schedule's list, and to no rep.</param>
public sealed record SendRepBudgetEmailCommand(
    bool Scheduled,
    DateTime? AsOf = null,
    List<string>? Recipients = null,
    string? CallerName = null) : IRequest<ErrorOr<RepBudgetEmailResult>>;

/// <summary>The body of <c>POST api/rep-budgets/email</c>.</summary>
public sealed record SendRepBudgetEmailRequest(DateTime? AsOf, List<string>? Recipients);

/// <summary>What a send did.</summary>
/// <param name="AsOf">The day the report runs to.</param>
/// <param name="Sent">The addresses the email reached.</param>
/// <param name="Failed">The addresses it could not be sent to.</param>
/// <param name="Skipped">True when a scheduled send had nothing to do, and <paramref name="Reason"/> says why.</param>
/// <param name="Reason">Why a send was skipped, or null.</param>
public sealed record RepBudgetEmailResult(DateTime AsOf, List<string> Sent, List<string> Failed, bool Skipped, string? Reason);

/// <remarks>
/// One message per recipient, as the other management emails, so one bad address costs nobody else their copy.
/// The report is read once; each rep's copy is cut from it.
/// </remarks>
public sealed class SendRepBudgetEmailHandler(
    ApplicationDbContext db,
    IMediator mediator,
    IEmailService emailService,
    IAuditService auditService,
    ILogger<SendRepBudgetEmailHandler> logger,
    TimeProvider? clock = null)
    : IRequestHandler<SendRepBudgetEmailCommand, ErrorOr<RepBudgetEmailResult>>
{
    public async Task<ErrorOr<RepBudgetEmailResult>> Handle(SendRepBudgetEmailCommand request, CancellationToken cancellationToken)
    {
        var today = AuditService.ToCAT((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime).Date;
        var asOf = (request.Scheduled ? null : request.AsOf)?.Date ?? today.AddDays(-1);
        if (asOf > today)
        {
            return Errors.RepBudgets.FutureDay;
        }

        var schedule = await RepBudgetEmailKeys.LoadAsync(db, cancellationToken);
        if (request.Scheduled && WhyNot(schedule, asOf) is { } reason)
        {
            logger.LogInformation("Rep budget email for {AsOf:yyyy-MM-dd} not sent: {Reason}", asOf, reason);
            return new RepBudgetEmailResult(asOf, [], [], true, reason);
        }

        var named = request.Recipients is { Count: > 0 } list ? RepBudgetEmailKeys.Addresses(string.Join(',', list)) : null;
        if (named?.FirstOrDefault(address => !RepBudgetEmailKeys.IsAddress(address)) is { } wrong)
        {
            return Errors.RepBudgets.InvalidEmail(wrong);
        }

        var management = named ?? schedule.Recipients;
        var toReps = named is null && schedule.SendToReps;

        var read = await mediator.Send(new GetRepBudgetReportQuery(asOf), cancellationToken);
        if (read.IsError)
        {
            return read.Errors;
        }

        var report = read.Value;
        var generated = AuditService.ToCAT(report.GeneratedAtUtc);
        var copies = new List<(string Address, RepBudgetReport Report, string Audience)>();
        copies.AddRange(management.Select(address => (address, report, "All reps")));
        if (toReps)
        {
            copies.AddRange(report.Reps
                .Where(rep => rep.Email is not null && !management.Contains(rep.Email, StringComparer.OrdinalIgnoreCase))
                .Select(rep => (rep.Email!, ForRep(report, rep), $"{rep.Name}'s chains")));
        }

        if (copies.Count == 0)
        {
            return Errors.RepBudgets.NoRecipients;
        }

        var sent = new List<string>();
        var failed = new List<string>();
        foreach (var (address, copy, audience) in copies)
        {
            var attachment = new List<(byte[] content, string fileName, string mimeType)>
            {
                (RepBudgetWorkbook.Build(copy), RepBudgetWorkbook.FileName(copy), RepBudgetWorkbook.ContentType)
            };
            var delivered = await emailService.SendEmailAsync(
                address, Subject(copy), RepBudgetEmailBody.Build(copy, audience, generated), attachment, null, cancellationToken);
            (delivered ? sent : failed).Add(address);
        }

        if (request.Scheduled && sent.Count > 0)
        {
            await RepBudgetEmailKeys.StageAsync(db, RepBudgetEmailKeys.LastSent, "date", asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "The last day the sales rep budget email was sent for.", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        await AuditAsync(request, asOf, sent, failed);
        if (sent.Count == 0)
        {
            logger.LogWarning("Rep budget email for {AsOf:yyyy-MM-dd} reached nobody: {Failed}", asOf, string.Join(", ", failed));
            return Errors.RepBudgets.EmailNotDelivered;
        }

        return new RepBudgetEmailResult(asOf, sent, failed, false, null);
    }

    /// <summary>Why the scheduled send should not go out, or null when it should.</summary>
    internal static string? WhyNot(RepBudgetEmailSchedule schedule, DateTime asOf) =>
        !schedule.Enabled ? "the budget email is switched off"
        : schedule.LastSentFor == asOf ? "it has already been sent"
        : null;

    /// <summary>The report cut down to one rep's chains.</summary>
    internal static RepBudgetReport ForRep(RepBudgetReport report, RepBudgetRepRow rep) =>
        report with
        {
            Reps = [rep],
            Total = rep.Total,
            StoresWithoutCustomer = rep.Chains.Sum(chain => chain.Stores.Count(store => string.IsNullOrWhiteSpace(store.CardCode)))
        };

    private static string Subject(RepBudgetReport report)
    {
        var achieved = report.Total.PercentToDate is { } percent
            ? $" · {percent.ToString("0.0", CultureInfo.InvariantCulture)}% of budget to date"
            : string.Empty;
        return $"Rep budgets to {report.AsOf.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)}{achieved}";
    }

    private async Task AuditAsync(SendRepBudgetEmailCommand request, DateTime asOf, List<string> sent, List<string> failed)
    {
        try
        {
            await auditService.LogAsync(
                AuditActions.SendRepBudgetEmail,
                "RepBudgetEmail",
                asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                $"Rep budget email to {asOf:yyyy-MM-dd} "
                    + (request.Scheduled ? "sent on schedule" : $"sent by {request.CallerName ?? "an admin"}")
                    + $" to {(sent.Count == 0 ? "nobody" : string.Join(", ", sent))}"
                    + (failed.Count == 0 ? string.Empty : $"; not delivered to {string.Join(", ", failed)}"),
                sent.Count > 0,
                sent.Count > 0 ? null : "No recipient accepted the email.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the rep budget email send");
        }
    }
}
