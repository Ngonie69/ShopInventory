using ErrorOr;
using MediatR;
using ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;

namespace ShopInventory.Features.VanSalesReports.Commands.SaveVanMonthTargets;

/// <summary>
/// Sets the trucks' sales targets for one month. Each listed truck's target is taken as given: a figure
/// sets it, and a blank or zero clears it, so the month falls back to the truck's daily target. Trucks not
/// listed are left as they are.
/// </summary>
/// <param name="Month">Any day of the month; the first is used.</param>
public sealed record SaveVanMonthTargetsCommand(
    DateTime Month,
    IReadOnlyList<VanRouteMonthTargetInput> Targets,
    Guid? ActingUserId
) : IRequest<ErrorOr<VanMonthTargetsResult>>;

/// <summary>One truck's target for the month, VAT included; null or zero clears it.</summary>
public sealed record VanRouteMonthTargetInput(int RouteId, decimal? SalesTarget);
