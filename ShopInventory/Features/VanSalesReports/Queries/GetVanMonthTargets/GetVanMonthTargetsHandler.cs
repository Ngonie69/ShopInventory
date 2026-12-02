using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;

namespace ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;

public sealed class GetVanMonthTargetsHandler(ApplicationDbContext db)
    : IRequestHandler<GetVanMonthTargetsQuery, ErrorOr<VanMonthTargetsResult>>
{
    public static readonly DateTime EarliestMonth = new(2020, 1, 1);
    public static readonly DateTime LatestMonth = new(2100, 12, 1);

    public async Task<ErrorOr<VanMonthTargetsResult>> Handle(GetVanMonthTargetsQuery query, CancellationToken cancellationToken)
    {
        var month = VanRouteTargets.MonthOf(query.Month);
        if (month < EarliestMonth || month > LatestMonth)
        {
            return Errors.VanTargets.MonthOutOfRange;
        }

        return await LoadAsync(db, month, cancellationToken);
    }

    /// <summary>The month as it stands. Also what a save hands back, so the page shows what was kept.</summary>
    public static async Task<VanMonthTargetsResult> LoadAsync(ApplicationDbContext db, DateTime month, CancellationToken cancellationToken)
    {
        var targets = await db.VanRouteMonthTargets
            .AsNoTracking()
            .Where(target => target.Month == month)
            .Select(target => new { target.RouteId, target.SalesTarget, target.UpdatedByName, target.UpdatedAt, target.CreatedAt })
            .ToListAsync(cancellationToken);

        var targeted = targets.Select(target => target.RouteId).ToList();

        // Live trucks always; a retired one only where it still has a target for the month, so a figure
        // set before it was retired is not hidden from the people who would want to clear it.
        var routes = await db.Routes
            .AsNoTracking()
            .Where(route => (route.IsActive && route.DeletedAt == null) || targeted.Contains(route.Id))
            .Select(route => new
            {
                route.Id,
                route.Code,
                route.Name,
                route.Territory,
                route.DailySalesTarget,
                IsLive = route.IsActive && route.DeletedAt == null
            })
            .ToListAsync(cancellationToken);

        var workingDays = VanRouteTargets.WorkingDaysIn(month);
        var byRoute = targets.ToDictionary(target => target.RouteId);

        var rows = routes
            .OrderBy(route => route.Territory)
            .ThenBy(route => route.Name)
            .Select(route =>
            {
                byRoute.TryGetValue(route.Id, out var target);
                return new VanRouteMonthTargetDto(
                    route.Id,
                    route.Code,
                    route.Name,
                    route.Territory,
                    route.IsLive,
                    target?.SalesTarget,
                    route.DailySalesTarget,
                    route.DailySalesTarget * workingDays,
                    target?.UpdatedByName,
                    target is null ? null : target.UpdatedAt ?? target.CreatedAt);
            })
            .ToList();

        return new VanMonthTargetsResult(month, workingDays, rows);
    }
}
