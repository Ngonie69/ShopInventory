using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesReports.Commands.SaveVanMonthTargets;

public sealed class SaveVanMonthTargetsHandler(
    ApplicationDbContext db,
    IAuditService auditService,
    ILogger<SaveVanMonthTargetsHandler> logger
) : IRequestHandler<SaveVanMonthTargetsCommand, ErrorOr<VanMonthTargetsResult>>
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public async Task<ErrorOr<VanMonthTargetsResult>> Handle(SaveVanMonthTargetsCommand command, CancellationToken cancellationToken)
    {
        var month = VanRouteTargets.MonthOf(command.Month);
        if (month < GetVanMonthTargetsHandler.EarliestMonth || month > GetVanMonthTargetsHandler.LatestMonth)
        {
            return Errors.VanTargets.MonthOutOfRange;
        }

        if (command.Targets.Any(target => target.SalesTarget is < 0))
        {
            return Errors.VanTargets.TargetNegative;
        }

        if (command.Targets.Any(target => target.SalesTarget > Errors.VanTargets.MaximumMonthTarget))
        {
            return Errors.VanTargets.TargetTooLarge;
        }

        if (command.Targets.GroupBy(target => target.RouteId).Any(group => group.Count() > 1))
        {
            return Errors.VanTargets.RouteRepeated;
        }

        var routeIds = command.Targets.Select(target => target.RouteId).ToList();
        var routes = await db.Routes
            .AsNoTracking()
            .Where(route => routeIds.Contains(route.Id) && route.DeletedAt == null)
            .Select(route => new { route.Id, route.Code })
            .ToDictionaryAsync(route => route.Id, route => route.Code, cancellationToken);

        if (routeIds.FirstOrDefault(id => !routes.ContainsKey(id)) is var missing and not 0)
        {
            return Errors.VanTargets.RouteNotFound(missing);
        }

        var existing = await db.VanRouteMonthTargets
            .AsTracking()
            .Where(target => target.Month == month && routeIds.Contains(target.RouteId))
            .ToDictionaryAsync(target => target.RouteId, cancellationToken);

        var actor = command.ActingUserId is { } actorId
            ? await db.Users.AsNoTracking().Where(user => user.Id == actorId).Select(user => user.Username).FirstOrDefaultAsync(cancellationToken)
            : null;

        var changes = new List<string>();
        var now = DateTime.UtcNow;

        foreach (var input in command.Targets)
        {
            // Cents only: a target is money, and the reports total it to the cent.
            var wanted = input.SalesTarget is > 0 and { } figure ? decimal.Round(figure, 2) : (decimal?)null;
            existing.TryGetValue(input.RouteId, out var row);

            if (wanted is null)
            {
                if (row is not null)
                {
                    db.VanRouteMonthTargets.Remove(row);
                    changes.Add($"{routes[input.RouteId]} cleared (was {Money(row.SalesTarget)})");
                }

                continue;
            }

            if (row is null)
            {
                db.VanRouteMonthTargets.Add(new VanRouteMonthTargetEntity
                {
                    RouteId = input.RouteId,
                    Month = month,
                    SalesTarget = wanted.Value,
                    UpdatedByUserId = command.ActingUserId,
                    UpdatedByName = actor,
                    CreatedAt = now
                });
                changes.Add($"{routes[input.RouteId]} set to {Money(wanted)}");
            }
            else if (row.SalesTarget != wanted.Value)
            {
                changes.Add($"{routes[input.RouteId]} {Money(row.SalesTarget)} → {Money(wanted)}");
                row.SalesTarget = wanted.Value;
                row.UpdatedByUserId = command.ActingUserId;
                row.UpdatedByName = actor;
                row.UpdatedAt = now;
            }
        }

        if (changes.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Van month targets for {Month:yyyy-MM} saved by {Actor}: {Changes}",
                month, actor ?? "unknown", string.Join("; ", changes));

            try
            {
                await auditService.LogAsync(
                    "VanMonthTargetsSaved",
                    "VanRouteMonthTarget",
                    month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    $"Van sales targets for {month.ToString("MMMM yyyy", Us)}: {string.Join("; ", changes)}.",
                    true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The van month target change for {Month:yyyy-MM} could not be written to the audit log", month);
            }
        }

        return await GetVanMonthTargetsHandler.LoadAsync(db, month, cancellationToken);
    }

    private static string Money(decimal? amount) => amount is { } value ? value.ToString("$#,##0.##", Us) : "none";
}
