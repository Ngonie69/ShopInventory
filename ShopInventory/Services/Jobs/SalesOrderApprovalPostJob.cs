using Microsoft.Extensions.DependencyInjection;
using Quartz;
using ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;

namespace ShopInventory.Services;

/// <summary>
/// Posts approved sales orders to SAP, oldest approval first, one at a time.
/// </summary>
/// <remarks>
/// The approve call queues the post and wakes this job (<see cref="SalesOrderApprovalPostTrigger"/>);
/// the interval trigger is the safety net for a wake-up that did not arrive and for posts a stopping
/// node left behind. One at a time because SAP adds documents one after another anyway: three
/// approvals overlapping on 9 Dec 2026 each took about twice as long per line as one alone.
/// <para>
/// Each order gets its own scope, so one order's tracked state never leaks into the next. An order
/// whose post throws before its request was checked — the posting lock not coming free, the database
/// away — keeps its request and is tried again on the next pass.
/// </para>
/// </remarks>
[DisallowConcurrentExecution]
public sealed class SalesOrderApprovalPostJob(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<SalesOrderApprovalPostJob> logger) : IJob
{
    public const string JobName = "sales-order-approval-post";

    /// <summary>Approvals taken per pass; a busier queue is finished by the next pass.</summary>
    internal const int BatchSize = 50;

    public async Task Execute(IJobExecutionContext context)
    {
        await PostQueuedApprovalsAsync(context.CancellationToken);
    }

    internal async Task<int> PostQueuedApprovalsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SalesOrderPostRequest> requests;
        using (var scope = serviceScopeFactory.CreateScope())
        {
            requests = await scope.ServiceProvider
                .GetRequiredService<ISalesOrderService>()
                .GetRequestedSapPostsAsync(BatchSize, cancellationToken);
        }

        var served = 0;
        foreach (var request in requests)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var poster = scope.ServiceProvider.GetRequiredService<ApprovedSalesOrderPoster>();
                if (await poster.PostAsync(request, cancellationToken) != SalesOrderApprovalPostOutcome.Superseded)
                {
                    served++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Could not post approved sales order {OrderId} ({OrderNumber}) to SAP; it stays queued for the next pass",
                    request.OrderId,
                    request.OrderNumber);
            }
        }

        return served;
    }
}
