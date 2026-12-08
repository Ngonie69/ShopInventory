using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Data;

namespace ShopInventory.Web.Services;

/// <summary>Keeps the van sales management report's email schedules.</summary>
public interface IVanManagementReportEmailScheduleService
{
    Task<List<VanManagementReportEmailSchedule>> GetSchedulesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a new schedule or the changes to one. Either way the schedule is anchored at now, so a send time
    /// already past today is not sent for, and any failure it was carrying is cleared: it is a new schedule.
    /// </summary>
    Task<VanManagementReportEmailSchedule> SaveScheduleAsync(VanManagementReportEmailSchedule schedule, string? modifiedBy, CancellationToken cancellationToken = default);

    /// <summary>Pauses or resumes one. Resuming anchors it at now, like a save.</summary>
    Task SetEnabledAsync(int id, bool enabled, string? modifiedBy, CancellationToken cancellationToken = default);

    Task DeleteScheduleAsync(int id, string? modifiedBy, CancellationToken cancellationToken = default);

    /// <summary>Records a send that went out, clearing any failure.</summary>
    Task MarkSentAsync(int id, DateTime sentUtc, DateTime month, CancellationToken cancellationToken = default);

    /// <summary>Records a scheduled send that failed, counting the tries at that one due time.</summary>
    Task MarkFailedAsync(int id, DateTime dueUtc, DateTime attemptedUtc, string error, CancellationToken cancellationToken = default);
}

public sealed class VanManagementReportEmailScheduleService(
    IDbContextFactory<WebAppDbContext> dbContextFactory,
    ILogger<VanManagementReportEmailScheduleService> logger) : IVanManagementReportEmailScheduleService
{
    /// <summary>What a failure is cut to before it is stored; the log keeps the whole of it.</summary>
    private const int ErrorLimit = 1000;

    public async Task<List<VanManagementReportEmailSchedule>> GetSchedulesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.VanManagementReportEmailSchedules
            .AsNoTracking()
            .OrderBy(s => s.Name)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<VanManagementReportEmailSchedule> SaveScheduleAsync(
        VanManagementReportEmailSchedule schedule,
        string? modifiedBy,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var nowUtc = DateTime.UtcNow;

        VanManagementReportEmailSchedule target;
        if (schedule.Id == 0)
        {
            target = new VanManagementReportEmailSchedule
            {
                CreatedAtUtc = nowUtc,
                CreatedBy = modifiedBy
            };
            db.VanManagementReportEmailSchedules.Add(target);
        }
        else
        {
            target = await db.VanManagementReportEmailSchedules.FirstOrDefaultAsync(s => s.Id == schedule.Id, cancellationToken)
                ?? throw new InvalidOperationException("That schedule was deleted. Close the editor and add it again.");
        }

        target.Name = schedule.Name.Trim();
        target.Enabled = schedule.Enabled;
        target.Report = VanManagementReportEmailCalendar.ParseReport(schedule.Report).ToString();
        target.Frequency = schedule.Frequency;
        target.DaysOfWeek = schedule.DaysOfWeek;
        target.DayOfMonth = schedule.DayOfMonth;
        target.SendMinuteOfDay = PodScheduleTime.NormalizeMinuteOfDay(schedule.SendMinuteOfDay);
        target.ProductGroupId = schedule.ProductGroupId;
        target.ToRecipients = schedule.ToRecipients.Trim();
        target.CcRecipients = schedule.CcRecipients.Trim();
        target.AnchorDateUtc = nowUtc;
        ClearFailure(target);
        target.LastModifiedAtUtc = nowUtc;
        target.LastModifiedBy = modifiedBy;

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Van management report email schedule {Name} (#{Id}) {Action} by {User}: {Report}, {When} to {To}",
            target.Name,
            target.Id,
            schedule.Id == 0 ? "created" : "updated",
            modifiedBy,
            target.Report,
            VanManagementReportEmailCalendar.Describe(target),
            target.ToRecipients);

        return target;
    }

    public async Task SetEnabledAsync(int id, bool enabled, string? modifiedBy, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.VanManagementReportEmailSchedules.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existing is null || existing.Enabled == enabled)
        {
            return;
        }

        var nowUtc = DateTime.UtcNow;
        existing.Enabled = enabled;
        if (enabled)
        {
            // A schedule paused over a weekend must not send Saturday's email on Monday afternoon.
            existing.AnchorDateUtc = nowUtc;
            ClearFailure(existing);
        }

        existing.LastModifiedAtUtc = nowUtc;
        existing.LastModifiedBy = modifiedBy;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Van management report email schedule {Name} (#{Id}) {Action} by {User}",
            existing.Name,
            id,
            enabled ? "resumed" : "paused",
            modifiedBy);
    }

    public async Task DeleteScheduleAsync(int id, string? modifiedBy, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.VanManagementReportEmailSchedules.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        db.VanManagementReportEmailSchedules.Remove(existing);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Van management report email schedule {Name} (#{Id}) deleted by {User}",
            existing.Name,
            id,
            modifiedBy);
    }

    public async Task MarkSentAsync(int id, DateTime sentUtc, DateTime month, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.VanManagementReportEmailSchedules.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        existing.LastSentUtc = DateTime.SpecifyKind(sentUtc, DateTimeKind.Utc);
        existing.LastSentMonth = month.Date;
        ClearFailure(existing);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(int id, DateTime dueUtc, DateTime attemptedUtc, string error, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.VanManagementReportEmailSchedules.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        var due = DateTime.SpecifyKind(dueUtc, DateTimeKind.Utc);
        existing.FailedAttempts = existing.LastFailedDueUtc == due ? existing.FailedAttempts + 1 : 1;
        existing.LastFailedDueUtc = due;
        existing.LastAttemptUtc = DateTime.SpecifyKind(attemptedUtc, DateTimeKind.Utc);
        existing.LastError = error.Length > ErrorLimit ? error[..ErrorLimit] + "…" : error;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void ClearFailure(VanManagementReportEmailSchedule schedule)
    {
        schedule.LastFailedDueUtc = null;
        schedule.FailedAttempts = 0;
        schedule.LastAttemptUtc = null;
        schedule.LastError = null;
    }
}
