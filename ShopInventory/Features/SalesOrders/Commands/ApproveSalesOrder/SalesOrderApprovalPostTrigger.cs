using Quartz;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;

public interface ISalesOrderApprovalPostTrigger
{
    /// <summary>Asks the clustered post job to run now. Never throws.</summary>
    Task TriggerAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Fires <see cref="SalesOrderApprovalPostJob"/> once, now, so an approval reaches SAP in moments
/// rather than at the job's next pass.
/// </summary>
/// <remarks>
/// Through the scheduler rather than by posting from the request, so the post runs on whichever node
/// takes the job and never two at once. The job allows no concurrent run, so a trigger while a pass is
/// running simply runs next, and finds the new approval then.
/// </remarks>
public sealed class SalesOrderApprovalPostTrigger(
    ISchedulerFactory schedulerFactory,
    ILogger<SalesOrderApprovalPostTrigger> logger) : ISalesOrderApprovalPostTrigger
{
    public async Task TriggerAsync(CancellationToken cancellationToken)
    {
        try
        {
            var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
            await scheduler.TriggerJob(new JobKey(SalesOrderApprovalPostJob.JobName), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not wake the sales order approval post job; its next scheduled pass will post the order.");
        }
    }
}
