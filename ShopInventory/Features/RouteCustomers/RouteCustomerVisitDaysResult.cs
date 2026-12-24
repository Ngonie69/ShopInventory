namespace ShopInventory.Features.RouteCustomers;

/// <summary>A shop's calling pattern, as the operator screen shows it.</summary>
/// <param name="VisitDays">The weekdays it is called on every week.</param>
/// <param name="TripDays">
/// The days of an upcountry truck's trips it is called on. They come from the calling-schedule import, and
/// setting <paramref name="VisitDays"/> leaves them as they are.
/// </param>
public sealed record RouteCustomerVisitDaysResult(
    int RouteCustomerId,
    string Code,
    string Name,
    IReadOnlyList<DayOfWeek> VisitDays,
    IReadOnlyList<RouteCustomerTripDay> TripDays);

/// <summary>One weekday of one trip, trips numbered from 1.</summary>
public sealed record RouteCustomerTripDay(int WeekNumber, DayOfWeek DayOfWeek);
