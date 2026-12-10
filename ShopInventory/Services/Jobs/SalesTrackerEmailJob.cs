using MediatR;
using Quartz;
using ShopInventory.Features.SalesTracker;
using ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

namespace ShopInventory.Services;

/// <summary>
/// Emails the shop and vending sales tracker: the month to today at 17:30 CAT every day, and the month just
/// ended, final, at 07:45 CAT on the 1st — each when switched on.
/// </summary>
/// <remarks>
/// <para>
/// Two triggers on one job, so the two sends can never run at once. The 17:30 trigger sends the daily
/// tracker; the 07:45 one, which fires every morning so a missed 1st is caught up, sends the monthly report.
/// Each send remembers the day it last went out for, so one with nothing due does nothing.
/// </para>
/// <para>
/// 07:45 is a quarter of an hour after the sales performance email, so the two never read the month's sales
/// at once. 17:30 is the end of the shops' trading day; a till sale rung up later shows in the next day's
/// month to date.
/// </para>
/// </remarks>
[DisallowConcurrentExecution]
public sealed class SalesTrackerEmailJob(
    IServiceProvider serviceProvider,
    ILogger<SalesTrackerEmailJob> logger) : IJob
{
    public const string JobName = "sales-tracker-email";

    /// <summary>The job's own trigger, <c>sales-tracker-email-trigger</c>: the monthly report, every morning at 07:45.</summary>
    public const string MonthlySchedule = "0 45 7 * * ?";

    /// <summary>The second trigger's name; Quartz keys it <c>sales-tracker-daily-trigger</c>.</summary>
    public const string DailyTriggerName = "sales-tracker-daily";

    /// <summary>The daily tracker, every day at 17:30.</summary>
    public const string DailySchedule = "0 30 17 * * ?";

    public async Task Execute(IJobExecutionContext context)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var cadence = CadenceFor(context.Trigger.Key.Name);
        try
        {
            var result = await mediator.Send(new SendSalesTrackerEmailCommand(cadence, Scheduled: true), context.CancellationToken);
            if (result.IsError)
            {
                logger.LogWarning("Sales tracker {Cadence} email failed: {Error}", cadence, result.FirstError.Description);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sales tracker {Cadence} email pass failed", cadence);
        }
    }

    /// <summary>
    /// The daily tracker for the 17:30 trigger; the monthly report for anything else — the morning trigger,
    /// or the job fired by hand, which then sends nothing unless a month has just ended unsent.
    /// </summary>
    internal static string CadenceFor(string triggerName) =>
        triggerName == $"{DailyTriggerName}-trigger" ? SalesTrackerEmailCadence.Daily : SalesTrackerEmailCadence.Monthly;
}
