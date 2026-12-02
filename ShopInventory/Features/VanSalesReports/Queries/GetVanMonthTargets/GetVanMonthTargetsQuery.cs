using ErrorOr;
using MediatR;

namespace ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;

/// <summary>Every truck's sales target for one month, as the office set it or as its daily target gives it.</summary>
/// <param name="Month">Any day of the month; the first is used.</param>
public sealed record GetVanMonthTargetsQuery(DateTime Month) : IRequest<ErrorOr<VanMonthTargetsResult>>;

/// <summary>One month's targets, a row per truck.</summary>
/// <param name="Month">The first of the month.</param>
/// <param name="WorkingDays">Monday to Friday in the month: what a daily target is multiplied by, and a month target spread over.</param>
/// <param name="Routes">Every live truck, and any retired one that has a target for the month.</param>
public sealed record VanMonthTargetsResult(
    DateTime Month,
    int WorkingDays,
    IReadOnlyList<VanRouteMonthTargetDto> Routes)
{
    /// <summary>What the live trucks owe this month between them, VAT included; null when none has a target.</summary>
    public decimal? Total
    {
        get
        {
            var owed = Routes.Where(route => route.IsLive && route.EffectiveTarget is not null).ToList();
            return owed.Count == 0 ? null : owed.Sum(route => route.EffectiveTarget!.Value);
        }
    }
}

/// <summary>One truck's target for the month.</summary>
/// <param name="MonthTarget">The month's own target, VAT included; null when the office has not set one.</param>
/// <param name="DailySalesTarget">The route's daily target, which stands in for a month with none of its own.</param>
/// <param name="FromDailyTarget">The daily target times the month's working days: what the month is held to without its own target.</param>
/// <param name="UpdatedByName">Who last set the month's target; null with none set.</param>
public sealed record VanRouteMonthTargetDto(
    int RouteId,
    string Code,
    string Name,
    string? Territory,
    bool IsLive,
    decimal? MonthTarget,
    decimal? DailySalesTarget,
    decimal? FromDailyTarget,
    string? UpdatedByName,
    DateTime? UpdatedAtUtc)
{
    /// <summary>What the reports hold the truck to for the month: its own target, else the daily one's month.</summary>
    public decimal? EffectiveTarget => MonthTarget ?? FromDailyTarget;
}
