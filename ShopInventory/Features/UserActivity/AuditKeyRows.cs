using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.UserActivity;

/// <summary>The part of an audit row that counting and de-duplicating need.</summary>
public sealed record AuditKeyRow(int Id, DateTime Timestamp, string Username, string Action, bool IsSuccess, long Key);

/// <summary>
/// Reads the audit log newest first, a few columns of it, for the readers that have to see every row.
/// </summary>
/// <remarks>
/// A repeat is dropped by how long before the last kept row it was written, so whether a row counts
/// depends on the rows before it. A GROUP BY cannot say that, which is why these rows are read and
/// counted here instead of in SQL. They stay on this side of the API: a caller is sent the totals.
///
/// The log is read in batches, each starting after the last row of the one before. A reader that has
/// what it needs stops there, no batch holds the whole period in memory, and no single command runs
/// for the length of the period.
/// </remarks>
internal static class AuditKeyRows
{
    private const int BatchSize = 10_000;

    public static IQueryable<AuditLog> Matching(
        this IQueryable<AuditLog> logs,
        DateTime? startDate,
        DateTime? endDate,
        string? username,
        string? action,
        bool ignoreCase)
    {
        if (ToUtc(startDate) is { } from)
            logs = logs.Where(log => log.Timestamp >= from);

        if (ToUtc(endDate) is { } to)
            logs = logs.Where(log => log.Timestamp <= to);

        if (!string.IsNullOrWhiteSpace(username))
        {
            var upper = username.ToUpperInvariant();
            logs = ignoreCase
                ? logs.Where(log => log.Username.ToUpper() == upper)
                : logs.Where(log => log.Username == username);
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            var upper = action.ToUpperInvariant();
            logs = ignoreCase
                ? logs.Where(log => log.Action.ToUpper() == upper)
                : logs.Where(log => log.Action == action);
        }

        return logs;
    }

    public static async IAsyncEnumerable<AuditKeyRow> ReadNewestFirstAsync(
        this IQueryable<AuditLog> logs,
        int firstBatchSize = BatchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var batchSize = Math.Clamp(firstBatchSize, 1, BatchSize);
        var remaining = logs;

        while (true)
        {
            var batch = await remaining
                .OrderByDescending(log => log.Timestamp)
                .ThenByDescending(log => log.Id)
                .Take(batchSize)
                .Select(log => new
                {
                    log.Id,
                    log.Timestamp,
                    log.Username,
                    log.UserRole,
                    log.Action,
                    log.EntityType,
                    log.EntityId,
                    log.IsSuccess,
                    // The two long columns, only where the key uses them.
                    Details = log.EntityType == null || log.EntityType == string.Empty ? log.Details : null,
                    ErrorMessage = log.IsSuccess ? null : log.ErrorMessage
                })
                .ToListAsync(cancellationToken);

            foreach (var row in batch)
            {
                yield return new AuditKeyRow(
                    row.Id,
                    row.Timestamp,
                    row.Username,
                    row.Action,
                    row.IsSuccess,
                    AuditDuplicateRule.KeyOf(
                        row.Username, row.UserRole, row.Action, row.EntityType, row.EntityId,
                        row.Details, row.ErrorMessage, row.IsSuccess));
            }

            if (batch.Count < batchSize)
                yield break;

            // The first condition repeats what the second implies, because it is the one an index on
            // Timestamp can start from.
            var (lastId, lastTimestamp) = (batch[^1].Id, batch[^1].Timestamp);
            remaining = logs.Where(log =>
                log.Timestamp <= lastTimestamp && (log.Timestamp < lastTimestamp || log.Id < lastId));
            batchSize = BatchSize;
        }
    }

    /// <summary>Npgsql refuses to compare the column with a time that is not marked UTC.</summary>
    private static DateTime? ToUtc(DateTime? value) => value?.Kind switch
    {
        null => null,
        DateTimeKind.Local => value.Value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
    };
}
