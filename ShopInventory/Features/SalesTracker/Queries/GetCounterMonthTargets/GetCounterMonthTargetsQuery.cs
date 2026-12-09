using ErrorOr;
using MediatR;

namespace ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;

/// <summary>A month's shop and vending targets, with every shop and vending centre that could be given one.</summary>
public sealed record GetCounterMonthTargetsQuery(DateTime Month) : IRequest<ErrorOr<CounterMonthTargets>>;

/// <summary>A month's targets as the targets page edits them.</summary>
/// <param name="VatRate">The standard VAT rate as a fraction (0.155), to work one target figure from the other.</param>
/// <param name="Outlets">Every saved target in its order, then every active shop and vending centre without one.</param>
/// <param name="Month">The first of the month the targets are for.</param>
/// <param name="DaysInMonth">Calendar days in the month.</param>
public sealed record CounterMonthTargets(
    DateTime Month,
    int DaysInMonth,
    decimal VatRate,
    List<CounterMonthTargetRow> Outlets);

/// <summary>One shop or vending centre's target for the month; the figures are null when it has none.</summary>
/// <param name="Code">A shop's warehouse or a vending centre's business partner.</param>
/// <param name="Hint">Where the outlet's stock sits — a vending centre's warehouses — for telling outlets apart.</param>
/// <param name="Business">"shops" or "vending".</param>
/// <param name="Label">The outlet's name on the tracker.</param>
/// <param name="IsSaved">Whether the month has a target saved for this outlet.</param>
/// <param name="TargetExclVat">The month's target before VAT.</param>
/// <param name="TargetInclVat">The month's target with VAT.</param>
/// <param name="TargetDays">The days the month's target is spread over.</param>
/// <param name="SortOrder">Where the outlet sits in its business's list.</param>
/// <param name="UpdatedByName">Who last saved the target.</param>
/// <param name="UpdatedAtUtc">When the target was last saved, UTC.</param>
public sealed record CounterMonthTargetRow(
    string Business,
    string Code,
    string Label,
    string? Hint,
    bool IsSaved,
    decimal? TargetExclVat,
    decimal? TargetInclVat,
    int? TargetDays,
    int SortOrder,
    string? UpdatedByName,
    DateTime? UpdatedAtUtc);
