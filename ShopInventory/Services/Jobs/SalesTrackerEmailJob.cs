using MediatR;
using Quartz;
using ShopInventory.Features.SalesTracker;
using ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

namespace ShopInventory.Services;

/// <summary>
/// Emails the shop and vending sales tracker: the month to yesterday every morning, and the month just
/// ended, final, on the 1st — each at 07:45 CAT when switched on.
/// </summary>
/// <remarks>
/// Runs every morning and asks for both; each send remembers the day it last went out for, so one with
/// nothing due does nothing. 07:45, a quarter of an hour after the sales performance email, so the two
/// never read the month's sales at once.
/// </remarks>
[DisallowConcurrentExecution]
public sealed class SalesTrackerEmailJob(
    IServiceProvider serviceProvider,
    ILogger<SalesTrackerEmailJob> logger) : IJob
{
    public const string JobName = "sales-tracker-email";

    public const string Schedule = "0 45 7 * * ?";

    public async Task Execute(IJobExecutionContext context)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        // Monthly first: on the 1st it decides whether yesterday's daily email is needed at all.
        foreach (var cadence in SalesTrackerEmailCadence.All.Reverse())
        {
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
                // One cadence failing must not stop the other; tomorrow's run catches a monthly one up.
                logger.LogError(ex, "Sales tracker {Cadence} email pass failed", cadence);
            }
        }
    }
}
