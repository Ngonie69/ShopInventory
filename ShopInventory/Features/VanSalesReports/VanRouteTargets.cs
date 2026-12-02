using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Features.VanSalesReports.Queries.GetVanDailyTruckReport;

namespace ShopInventory.Features.VanSalesReports;

/// <summary>
/// What each truck is expected to sell, by day and over a period: its month's own target where the office
/// set one, else its route's daily target on each working day.
/// </summary>
/// <remarks>
/// <para>
/// A month target is spread evenly over the month's working days (Monday to Friday, as
/// <see cref="GetVanDailyTruckReportHandler.IsWorkingDay"/> counts them). Over a whole month that gives back
/// exactly the figure entered; over part of one, its share. A month with no target of its own is read the
/// way every month was before month targets existed: the daily target on each working day.
/// </para>
/// <para>
/// A period target is worked out month by month and never by adding up the rounded day figures, so a
/// month's total is never a cent off what was entered.
/// </para>
/// </remarks>
public sealed class VanRouteTargets
{
    private readonly IReadOnlyDictionary<(int RouteId, DateTime Month), decimal> _months;

    public VanRouteTargets(IReadOnlyDictionary<(int RouteId, DateTime Month), decimal> months) => _months = months;

    public static readonly VanRouteTargets None = new(new Dictionary<(int, DateTime), decimal>());

    /// <summary>The month targets of these routes for every month the period touches.</summary>
    public static async Task<VanRouteTargets> LoadAsync(
        ApplicationDbContext db,
        IReadOnlyCollection<int> routeIds,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        var firstMonth = MonthOf(from);
        var lastMonth = MonthOf(to);

        var rows = await db.VanRouteMonthTargets
            .AsNoTracking()
            .Where(target => routeIds.Contains(target.RouteId) && target.Month >= firstMonth && target.Month <= lastMonth)
            .Select(target => new { target.RouteId, target.Month, target.SalesTarget })
            .ToListAsync(cancellationToken);

        return new VanRouteTargets(rows.ToDictionary(row => (row.RouteId, row.Month.Date), row => row.SalesTarget));
    }

    public static DateTime MonthOf(DateTime day) => new(day.Year, day.Month, 1);

    /// <summary>Monday to Friday in the month.</summary>
    public static int WorkingDaysIn(DateTime month)
    {
        var first = MonthOf(month);
        var count = 0;

        for (var day = first; day.Month == first.Month; day = day.AddDays(1))
        {
            if (GetVanDailyTruckReportHandler.IsWorkingDay(day))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>The month's own target, if the office set one.</summary>
    public decimal? MonthTarget(int routeId, DateTime month) =>
        _months.TryGetValue((routeId, MonthOf(month)), out var target) ? target : null;

    /// <summary>What the truck owes on one day, to the cent: nothing at the weekend.</summary>
    public decimal? ForDay(int routeId, decimal? dailyTarget, DateTime day)
    {
        if (!GetVanDailyTruckReportHandler.IsWorkingDay(day))
        {
            return null;
        }

        return MonthTarget(routeId, day) is { } month
            ? decimal.Round(month / WorkingDaysIn(day), 2)
            : dailyTarget;
    }

    /// <summary>
    /// What the truck owes over these working days: each month's target in proportion to its working days
    /// among them, or the daily target for each where a month has none. Null when no day carries a target.
    /// </summary>
    public decimal? ForDays(int routeId, decimal? dailyTarget, IEnumerable<DateTime> workingDays)
    {
        decimal? total = null;

        foreach (var month in workingDays.GroupBy(MonthOf))
        {
            var days = month.Count();
            // Over the whole month, target × n / n is the target exactly; over part of it, its share to the cent.
            decimal? share = MonthTarget(routeId, month.Key) is { } target
                ? decimal.Round(target * days / WorkingDaysIn(month.Key), 2)
                : dailyTarget * days;

            if (share is { } value)
            {
                total = (total ?? 0m) + value;
            }
        }

        return total;
    }
}
