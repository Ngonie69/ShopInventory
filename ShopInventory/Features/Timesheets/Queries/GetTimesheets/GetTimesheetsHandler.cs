using ErrorOr;
using MediatR;
using ShopInventory.Data;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.Timesheets.Queries.GetTimesheets;

public sealed class GetTimesheetsHandler(
    ApplicationDbContext db
) : IRequestHandler<GetTimesheetsQuery, ErrorOr<TimesheetListResult>>
{
    public async Task<ErrorOr<TimesheetListResult>> Handle(
        GetTimesheetsQuery request,
        CancellationToken cancellationToken)
    {
        // Pinned, not filtered. No caller can widen this to van sales rows.
        var query = db.TimesheetEntries
            .AsNoTracking()
            .Where(t => t.Channel == TimesheetChannel.Merchandiser);

        if (request.UserId.HasValue)
            query = query.Where(t => t.UserId == request.UserId.Value);

        if (!string.IsNullOrWhiteSpace(request.Username))
            query = query.Where(t => t.Username == request.Username);

        if (!string.IsNullOrWhiteSpace(request.CustomerCode))
            query = query.Where(t => t.CustomerCode == request.CustomerCode);

        if (request.FromDate.HasValue)
            query = query.Where(t => t.CheckInTime >= request.FromDate.Value);

        if (request.ToDate.HasValue)
            query = query.Where(t => t.CheckInTime <= request.ToDate.Value);

        // No group at all, rather than one of zeros, when nothing matched.
        var totals = await TotalsQuery(query).SingleOrDefaultAsync(cancellationToken) ?? new TimesheetTotals(0, 0, 0);

        var entries = await query
            .OrderByDescending(t => t.CheckInTime)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .Select(t => new TimesheetEntryDto(
                t.Id,
                t.UserId,
                t.Username,
                t.User != null ? ((t.User.FirstName ?? "") + " " + (t.User.LastName ?? "")).Trim() : null,
                t.CustomerCode,
                t.CustomerName,
                t.CheckInTime,
                t.CheckOutTime,
                t.CheckInLatitude,
                t.CheckInLongitude,
                t.CheckOutLatitude,
                t.CheckOutLongitude,
                t.CheckInNotes,
                t.CheckOutNotes,
                t.DurationMinutes,
                t.CheckInLocationSource,
                t.CheckOutLocationSource,
                t.CheckInLocationAccuracyMetres,
                t.CheckOutLocationAccuracyMetres,
                t.LocationUnavailableReason,
                t.CheckInRecordedAt,
                t.CheckOutRecordedAt))
            .ToListAsync(cancellationToken);

        return new TimesheetListResult(
            entries,
            totals.Visits,
            request.Page,
            request.PageSize,
            totals.Completed,
            totals.Visits - totals.Completed,
            totals.Minutes);
    }

    /// <summary>The figures over every visit that matched, whichever page of them is being read, as one grouped query.</summary>
    internal static IQueryable<TimesheetTotals> TotalsQuery(IQueryable<TimesheetEntryEntity> visits) =>
        visits
            .GroupBy(_ => 1)
            .Select(all => new TimesheetTotals(
                all.Count(),
                all.Count(t => t.CheckOutTime != null),
                all.Sum(t => t.DurationMinutes ?? 0)));

    internal sealed record TimesheetTotals(int Visits, int Completed, double Minutes);
}
