using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.DTOs;

namespace ShopInventory.Features.UserActivity.Queries.GetActivityFigures;

/// <summary>
/// Counts a period of the audit log in one pass, for a caller that would otherwise download it to count.
/// </summary>
/// <remarks>
/// The Web did download it, 500 rows a request, on every opening of its activity pages. On 2026-12-31
/// that used up the request limit all its users shared.
/// </remarks>
public sealed class GetActivityFiguresHandler(
    ApplicationDbContext context,
    ILogger<GetActivityFiguresHandler> logger
) : IRequestHandler<GetActivityFiguresQuery, ErrorOr<UserActivityFiguresDto>>
{
    public async Task<ErrorOr<UserActivityFiguresDto>> Handle(
        GetActivityFiguresQuery query,
        CancellationToken cancellationToken)
    {
        var request = query.Request;

        try
        {
            var callerKeys = (request.CallerKeys ?? []).ToHashSet();
            var repeats = new AuditDuplicateFilter();
            var users = new NameCounts();
            var actions = new NameCounts();
            var hours = new int[24];
            var shared = new List<UserActivitySharedRow>();
            var total = 0;
            var failed = 0;

            var rows = context.AuditLogs
                .AsNoTracking()
                .Matching(request.StartDate, request.EndDate, request.Username, request.Action, request.IgnoreCase)
                .ReadNewestFirstAsync(cancellationToken: cancellationToken);

            await foreach (var row in rows)
            {
                if (callerKeys.Contains(row.Key))
                {
                    shared.Add(new UserActivitySharedRow(
                        row.Id, row.Timestamp, row.Username, row.Action, row.IsSuccess, row.Key));
                    continue;
                }

                if (!repeats.Keep(row.Key, row.Timestamp))
                    continue;

                total++;
                if (!row.IsSuccess)
                    failed++;

                hours[row.Timestamp.Hour]++;
                users.Add(row.Username, row.Timestamp);
                actions.Add(row.Action, row.Timestamp);
            }

            return new UserActivityFiguresDto
            {
                TotalActions = total,
                FailedActions = failed,
                Users = users.ToList(),
                Actions = actions.ToList(),
                Hours = hours,
                Shared = shared
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error counting activities");
            return Errors.UserActivity.FetchFailed(ex.Message);
        }
    }

    private sealed class NameCounts
    {
        private readonly Dictionary<string, (int Count, DateTime Newest)> _names = new(StringComparer.Ordinal);

        public void Add(string name, DateTime timestamp)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            // The rows come newest first, so the first one seen is the newest.
            _names[name] = _names.TryGetValue(name, out var seen) ? (seen.Count + 1, seen.Newest) : (1, timestamp);
        }

        public List<UserActivityNameCount> ToList() =>
            [.. _names.Select(name => new UserActivityNameCount(name.Key, name.Value.Count, name.Value.Newest))];
    }
}
