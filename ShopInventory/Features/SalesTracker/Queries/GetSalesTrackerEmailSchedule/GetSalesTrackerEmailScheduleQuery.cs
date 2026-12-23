using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;

namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;

/// <summary>Whether the daily and monthly sales tracker emails are on, who gets them, and what they last sent.</summary>
public sealed record GetSalesTrackerEmailScheduleQuery : IRequest<ErrorOr<SalesTrackerEmailSchedule>>;

/// <summary>The sales tracker emails' schedule, as last saved.</summary>
/// <remarks><list type="table">
/// <item><term>DailyEnabled</term><description>Every day at 17:30 CAT: the month to today, so far.</description></item>
/// <item><term>MonthlyEnabled</term><description>The 1st at 07:45 CAT: the month just ended, final.</description></item>
/// <item><term>Cc, Bcc</term><description>Copied in on the email to the recipients, openly or unseen by the others.</description></item>
/// <item><term>LastDailySentFor</term><description>The last day a daily email went out for; a rerun for the same day sends nothing.</description></item>
/// </list></remarks>
public sealed record SalesTrackerEmailSchedule(
    bool DailyEnabled,
    bool MonthlyEnabled,
    List<string> Recipients,
    List<string> Cc,
    List<string> Bcc,
    string? UpdatedBy,
    DateTime? UpdatedAtUtc,
    DateTime? LastDailySentFor,
    DateTime? LastMonthlySentFor);

public sealed class GetSalesTrackerEmailScheduleHandler(ApplicationDbContext db)
    : IRequestHandler<GetSalesTrackerEmailScheduleQuery, ErrorOr<SalesTrackerEmailSchedule>>
{
    public async Task<ErrorOr<SalesTrackerEmailSchedule>> Handle(GetSalesTrackerEmailScheduleQuery request, CancellationToken cancellationToken) =>
        await LoadAsync(db, cancellationToken);

    internal static async Task<SalesTrackerEmailSchedule> LoadAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var rows = await SalesTrackerEmailKeys.ReadAsync(db, cancellationToken);
        var settings = rows
            .Where(row => !row.Key.StartsWith("SalesTrackerEmail.LastSent.", StringComparison.Ordinal))
            .ToList();

        return new SalesTrackerEmailSchedule(
            SalesTrackerEmailKeys.Flag(rows, SalesTrackerEmailKeys.Enabled(SalesTrackerEmailCadence.Daily)),
            SalesTrackerEmailKeys.Flag(rows, SalesTrackerEmailKeys.Enabled(SalesTrackerEmailCadence.Monthly)),
            SalesTrackerEmailKeys.Addresses(SalesTrackerEmailKeys.Text(rows, SalesTrackerEmailKeys.Recipients)),
            SalesTrackerEmailKeys.Addresses(SalesTrackerEmailKeys.Text(rows, SalesTrackerEmailKeys.Cc)),
            SalesTrackerEmailKeys.Addresses(SalesTrackerEmailKeys.Text(rows, SalesTrackerEmailKeys.Bcc)),
            SalesTrackerEmailKeys.Text(rows, SalesTrackerEmailKeys.UpdatedBy),
            settings.Count == 0 ? null : settings.Max(row => row.Value.UpdatedAt),
            SalesTrackerEmailKeys.Date(rows, SalesTrackerEmailKeys.LastSent(SalesTrackerEmailCadence.Daily)),
            SalesTrackerEmailKeys.Date(rows, SalesTrackerEmailKeys.LastSent(SalesTrackerEmailCadence.Monthly)));
    }
}
