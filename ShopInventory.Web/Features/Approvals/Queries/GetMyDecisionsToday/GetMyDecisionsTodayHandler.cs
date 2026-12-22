using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;

/// <summary>
/// Read from this app's own audit log, which every decision made on the inbox is written to. Decisions made on
/// a request's own page are not here, and the page says so.
/// </summary>
public sealed class GetMyDecisionsTodayHandler(
    IDbContextFactory<WebAppDbContext> dbContextFactory,
    ILogger<GetMyDecisionsTodayHandler> logger)
    : IRequestHandler<GetMyDecisionsTodayQuery, ErrorOr<IReadOnlyList<DecisionToday>>>
{
    private const int MaxRows = 200;

    public async Task<ErrorOr<IReadOnlyList<DecisionToday>>> Handle(GetMyDecisionsTodayQuery request, CancellationToken cancellationToken)
    {
        var username = request.Caller.Username;
        if (string.IsNullOrWhiteSpace(username))
        {
            return new List<DecisionToday>();
        }

        try
        {
            var midnight = IAuditService.ToUTC(IAuditService.ToCAT(DateTime.UtcNow).Date);
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var logs = await db.AuditLogs
                .AsNoTracking()
                .Where(log => log.Action == AuditActions.DecideOnApprovalsInbox
                    && log.Username == username
                    && log.IsSuccess
                    && log.Timestamp >= midnight)
                .OrderByDescending(log => log.Timestamp)
                .Take(MaxRows)
                .ToListAsync(cancellationToken);

            return logs
                .Select(log => new DecisionToday(
                    log.EntityType ?? "Request", log.EntityId ?? string.Empty, log.Details ?? string.Empty, IAuditService.ToCAT(log.Timestamp)))
                .ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not read today's decisions");
            return Errors.Approval.LoadFailed("Today's decisions could not be read.");
        }
    }
}
