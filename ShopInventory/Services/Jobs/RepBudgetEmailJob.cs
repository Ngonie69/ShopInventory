using MediatR;
using Quartz;
using ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;

namespace ShopInventory.Services;

/// <summary>
/// Emails the sales rep budgets to yesterday at 08:00 CAT every day, when switched on: every rep to
/// management, and each rep their own chains.
/// </summary>
/// <remarks>
/// 08:00 is after the 07:00, 07:30 and 07:45 management emails, so none of them reads SAP's month at once.
/// Yesterday, because the reps' invoices are posted through the day: the report is the budget workbooks'
/// "actual to" the day before, as they are filled in each morning. A missed morning is not sent late.
/// </remarks>
[DisallowConcurrentExecution]
public sealed class RepBudgetEmailJob(IServiceProvider serviceProvider, ILogger<RepBudgetEmailJob> logger) : IJob
{
    public const string JobName = "rep-budget-email";

    public const string Schedule = "0 0 8 * * ?";

    public async Task Execute(IJobExecutionContext context)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        try
        {
            var result = await mediator.Send(new SendRepBudgetEmailCommand(Scheduled: true), context.CancellationToken);
            if (result.IsError)
            {
                logger.LogWarning("Rep budget email failed: {Error}", result.FirstError.Description);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Rep budget email pass failed");
        }
    }
}
