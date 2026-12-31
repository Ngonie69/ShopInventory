using ErrorOr;
using MediatR;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.Timesheets.Queries.GetTimesheets;

/// <summary>
/// A page of merchandiser visits.
/// </summary>
/// <remarks>
/// There is no channel argument, and that is the point. This query used to take a nullable one, which
/// meant every caller decided for itself whether it wanted van rows — a report that simply forgot to
/// pass it aggregated both, and an endpoint that took it from the query string let any caller ask for
/// the other operation's data. Van sales visits are read by <c>GetVanVisitsQuery</c>, which is pinned
/// the same way in the other direction.
/// </remarks>
public sealed record GetTimesheetsQuery(
    int Page,
    int PageSize,
    Guid? UserId,
    string? Username,
    string? CustomerCode,
    DateTime? FromDate,
    DateTime? ToDate
) : IRequest<ErrorOr<TimesheetListResult>>;

/// <summary>
/// One page of visits, with four figures over every visit that matched: how many there are, how many have been checked
/// out of, how many are still open, and the time on site. A visit with no duration adds nothing to the time.
/// </summary>
public sealed record TimesheetListResult(
    List<TimesheetEntryDto> Entries,
    int TotalCount,
    int Page,
    int PageSize,
    int CompletedCount,
    int ActiveCount,
    double TotalMinutes
);

public sealed record TimesheetEntryDto(
    int Id,
    Guid UserId,
    string Username,
    string? FullName,
    string CustomerCode,
    string CustomerName,
    DateTime CheckInTime,
    DateTime? CheckOutTime,
    double? CheckInLatitude,
    double? CheckInLongitude,
    double? CheckOutLatitude,
    double? CheckOutLongitude,
    string? CheckInNotes,
    string? CheckOutNotes,
    double? DurationMinutes,
    string? CheckInLocationSource = null,
    string? CheckOutLocationSource = null,
    double? CheckInLocationAccuracyMetres = null,
    double? CheckOutLocationAccuracyMetres = null,
    string? LocationUnavailableReason = null,
    DateTime? CheckInRecordedAt = null,
    DateTime? CheckOutRecordedAt = null
)
{
    /// <summary>
    /// Whether this visit reached the server materially later than it happened — the handset was out
    /// of coverage and queued it.
    ///
    /// Computed here rather than projected, so it cannot be translated into SQL and cannot disagree
    /// with the two timestamps it reads. The threshold matches
    /// <see cref="Models.Entities.TimesheetEntryEntity.WasCapturedOffline"/>.
    /// </summary>
    public bool WasCapturedOffline =>
        IsLate(CheckInTime, CheckInRecordedAt) || IsLate(CheckOutTime, CheckOutRecordedAt);

    /// <summary>How long the record waited for signal, for a page that wants to say so.</summary>
    public TimeSpan? SyncDelay
    {
        get
        {
            var checkIn = Delay(CheckInTime, CheckInRecordedAt);
            var checkOut = Delay(CheckOutTime, CheckOutRecordedAt);

            if (checkIn is null) return checkOut;
            if (checkOut is null) return checkIn;

            return checkIn > checkOut ? checkIn : checkOut;
        }
    }

    private static TimeSpan? Delay(DateTime? occurred, DateTime? recorded) =>
        occurred.HasValue && recorded.HasValue ? recorded.Value - occurred.Value : null;

    private static bool IsLate(DateTime? occurred, DateTime? recorded) =>
        Delay(occurred, recorded) > TimeSpan.FromMinutes(2);
}
