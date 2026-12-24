using Quartz;

namespace ShopInventory.Services;

/// <summary>
/// Every <c>DesktopSalePosting:CancelledPaymentCheckMinutes</c> (30): asks SAP whether a daily payment has
/// been cancelled there and tells people once. See <see cref="CancelledDailyPaymentMonitor"/>.
/// </summary>
/// <remarks>
/// DisallowConcurrentExecution is per job key across the cluster, so two nodes never raise the same alert.
/// </remarks>
[DisallowConcurrentExecution]
public sealed class CancelledDailyPaymentJob(
    IServiceProvider serviceProvider,
    ILogger<CancelledDailyPaymentJob> logger) : IJob
{
    public const string JobName = "daily-payment-cancelled-check";

    public async Task Execute(IJobExecutionContext context)
    {
        await using var scope = serviceProvider.CreateAsyncScope();

        try
        {
            await scope.ServiceProvider.GetRequiredService<CancelledDailyPaymentMonitor>()
                .CheckAsync(DateTime.UtcNow, context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The next interval is the retry.
            logger.LogError(ex, "The check for cancelled daily payments failed.");
        }
    }
}
