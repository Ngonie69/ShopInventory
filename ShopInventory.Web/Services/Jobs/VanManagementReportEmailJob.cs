using Quartz;

namespace ShopInventory.Web.Services;

/// <summary>
/// Sends the van sales management report emails that are due. Polled every minute (see
/// <see cref="WebQuartzConfiguration"/>) because schedules are set to the minute; with nothing due it reads
/// one small table and stops. The Web's Quartz scheduler is clustered, so one node sends, once.
/// </summary>
/// <remarks>
/// A send is recorded only after the email server takes it, so a crash between the two can send a morning
/// twice; that is the better failure than a morning silently lost. A failed send is tried again after
/// <see cref="VanManagementReportEmailCalendar.RetryAfter"/>, at most
/// <see cref="VanManagementReportEmailCalendar.MaxAttempts"/> times, and the reason is shown on the schedule.
/// </remarks>
[DisallowConcurrentExecution]
public sealed class VanManagementReportEmailJob(
    IServiceScopeFactory scopeFactory,
    ILogger<VanManagementReportEmailJob> logger) : IJob
{
    public const string TriggeredBy = "System schedule";

    public async Task Execute(IJobExecutionContext context)
    {
        var cancellationToken = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var schedules = scope.ServiceProvider.GetRequiredService<IVanManagementReportEmailScheduleService>();
        var nowUtc = DateTime.UtcNow;

        var due = (await schedules.GetSchedulesAsync(cancellationToken))
            .Select(schedule => (Schedule: schedule, DueLocal: VanManagementReportEmailCalendar.DueToSendLocal(schedule, nowUtc)))
            .Where(entry => entry.DueLocal is not null)
            .ToList();

        if (due.Count == 0)
        {
            return;
        }

        var sender = scope.ServiceProvider.GetRequiredService<IVanManagementReportEmailService>();

        foreach (var (schedule, dueLocal) in due)
        {
            var result = await sender.SendAsync(schedule, dueLocal!.Value, TriggeredBy, cancellationToken);
            var attemptedUtc = DateTime.UtcNow;

            if (result.Success)
            {
                await schedules.MarkSentAsync(schedule.Id, attemptedUtc, result.Month, cancellationToken);
                logger.LogInformation(
                    "Scheduled van management report email {ScheduleName} (#{ScheduleId}) sent for {Month:yyyy-MM}.",
                    schedule.Name, schedule.Id, result.Month);
                continue;
            }

            await schedules.MarkFailedAsync(
                schedule.Id, PodScheduleTime.ToUtc(dueLocal.Value), attemptedUtc, result.Message, cancellationToken);
            logger.LogWarning(
                "Scheduled van management report email {ScheduleName} (#{ScheduleId}) failed (attempt {Attempt} of {MaxAttempts}): {Message}",
                schedule.Name,
                schedule.Id,
                schedule.LastFailedDueUtc == PodScheduleTime.ToUtc(dueLocal.Value) ? schedule.FailedAttempts + 1 : 1,
                VanManagementReportEmailCalendar.MaxAttempts,
                result.Message);
        }
    }
}
