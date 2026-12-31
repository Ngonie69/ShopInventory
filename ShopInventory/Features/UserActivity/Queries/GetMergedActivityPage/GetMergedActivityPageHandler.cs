using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.DTOs;

namespace ShopInventory.Features.UserActivity.Queries.GetMergedActivityPage;

/// <summary>
/// One page of the audit log merged with the caller's own rows, newest first and without repeats.
/// </summary>
/// <remarks>
/// The caller cannot merge a page itself without every row before it, because which rows fall on the
/// page depends on how the two logs interleave down to there. So it sends the times and keys of its
/// rows instead, and gets back this API's rows whole and its own by id.
/// </remarks>
public sealed class GetMergedActivityPageHandler(
    ApplicationDbContext context,
    ILogger<GetMergedActivityPageHandler> logger
) : IRequestHandler<GetMergedActivityPageQuery, ErrorOr<UserActivityPageDto>>
{
    /// <summary>Read beyond the page at first, so a few repeats do not cost a second query.</summary>
    private const int RowsToSpare = 200;

    public async Task<ErrorOr<UserActivityPageDto>> Handle(
        GetMergedActivityPageQuery query,
        CancellationToken cancellationToken)
    {
        var request = query.Request;

        try
        {
            var callerRows = (request.CallerRows ?? [])
                .OrderByDescending(row => row.Timestamp)
                .ThenByDescending(row => row.Id)
                .ToList();
            var pageEnd = (long)request.Skip + request.Take;

            var (page, hasMore) = await ReadPageAsync(
                context.AuditLogs
                    .AsNoTracking()
                    .Matching(request.StartDate, request.EndDate, request.Username, request.Action, request.IgnoreCase)
                    .ReadNewestFirstAsync((int)Math.Min(pageEnd + RowsToSpare, int.MaxValue), cancellationToken),
                callerRows,
                request.Skip,
                pageEnd);

            var activities = await ReadActivitiesAsync(
                page.Where(row => !row.IsCallers).Select(row => row.Id).ToList(),
                cancellationToken);

            return new UserActivityPageDto
            {
                Rows = page
                    .Select(row => row.IsCallers
                        ? new UserActivityPageRow(null, row.Id)
                        : new UserActivityPageRow(activities.GetValueOrDefault(row.Id), null))
                    .Where(row => row.Activity is not null || row.CallerRowId is not null)
                    .ToList(),
                HasMore = hasMore
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error reading a merged page of activities");
            return Errors.UserActivity.FetchFailed(ex.Message);
        }
    }

    private static async Task<(List<(int Id, bool IsCallers)> Page, bool HasMore)> ReadPageAsync(
        IAsyncEnumerable<AuditKeyRow> rows,
        List<CallerActivityRow> callerRows,
        int skip,
        long pageEnd)
    {
        var page = new List<(int Id, bool IsCallers)>();
        var repeats = new AuditDuplicateFilter();
        var kept = 0L;
        var nextCallerRow = 0;

        await using var ownRows = rows.GetAsyncEnumerator();
        var hasOwnRow = await ownRows.MoveNextAsync();

        while (hasOwnRow || nextCallerRow < callerRows.Count)
        {
            var callerRow = nextCallerRow < callerRows.Count ? callerRows[nextCallerRow] : null;
            var isCallers = callerRow is not null && (!hasOwnRow || ComesFirst(callerRow, ownRows.Current));
            var (id, timestamp, key) = isCallers
                ? (callerRow!.Id, callerRow.Timestamp, callerRow.Key)
                : (ownRows.Current.Id, ownRows.Current.Timestamp, ownRows.Current.Key);

            if (repeats.Keep(key, timestamp))
            {
                if (kept == pageEnd)
                    return (page, true);

                if (kept++ >= skip)
                    page.Add((id, isCallers));
            }

            if (isCallers)
                nextCallerRow++;
            else
                hasOwnRow = await ownRows.MoveNextAsync();
        }

        return (page, false);
    }

    /// <summary>Newest first, then highest id, then the caller's.</summary>
    private static bool ComesFirst(CallerActivityRow callerRow, AuditKeyRow ownRow) =>
        callerRow.Timestamp != ownRow.Timestamp
            ? callerRow.Timestamp > ownRow.Timestamp
            : callerRow.Id >= ownRow.Id;

    private async Task<Dictionary<int, UserActivityItem>> ReadActivitiesAsync(
        List<int> ids,
        CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await context.AuditLogs
                .AsNoTracking()
                .Where(log => ids.Contains(log.Id))
                .Select(log => new UserActivityItem
                {
                    Id = log.Id,
                    Username = log.Username,
                    UserRole = log.UserRole,
                    Action = log.Action,
                    EntityType = log.EntityType,
                    EntityId = log.EntityId,
                    Details = log.Details,
                    IpAddress = log.IpAddress,
                    UserAgent = log.UserAgent,
                    PageUrl = log.PageUrl,
                    IsSuccess = log.IsSuccess,
                    ErrorMessage = log.ErrorMessage,
                    AppVersion = log.AppVersion,
                    DeviceModel = log.DeviceModel,
                    Timestamp = log.Timestamp
                })
                .ToDictionaryAsync(activity => activity.Id, cancellationToken);
}
