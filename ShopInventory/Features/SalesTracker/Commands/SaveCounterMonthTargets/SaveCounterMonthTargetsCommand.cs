using ErrorOr;
using MediatR;
using ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;

namespace ShopInventory.Features.SalesTracker.Commands.SaveCounterMonthTargets;

/// <summary>
/// Replaces a month's shop and vending targets with <paramref name="Targets"/>: each listed outlet is set,
/// and an outlet the month had that is not listed loses its target.
/// </summary>
public sealed record SaveCounterMonthTargetsCommand(
    DateTime Month,
    List<CounterMonthTargetInput> Targets,
    Guid? ActingUserId
) : IRequest<ErrorOr<CounterMonthTargets>>;

/// <param name="Business"><c>shops</c> or <c>vending</c>.</param>
/// <param name="Code">A shop's warehouse or a vending centre's business partner.</param>
/// <param name="Label">The name the outlet is reported under.</param>
/// <param name="TargetExclVat">Before VAT; when left out it is worked from the figure with VAT at the standard rate.</param>
/// <param name="TargetDays">The days the daily target is spread over; the days in the month when left out.</param>
/// <param name="TargetInclVat">The month's target with VAT, in dollars.</param>
/// <param name="SortOrder">Where the outlet sits in its business's list; the order given when left out.</param>
public sealed record CounterMonthTargetInput(
    string Business,
    string Code,
    string Label,
    decimal? TargetExclVat,
    decimal TargetInclVat,
    int? TargetDays,
    int? SortOrder);

/// <summary>The body of <c>PUT api/sales-tracker/targets</c>.</summary>
public sealed record SaveCounterMonthTargetsRequest(DateTime Month, List<CounterMonthTargetInput>? Targets);
