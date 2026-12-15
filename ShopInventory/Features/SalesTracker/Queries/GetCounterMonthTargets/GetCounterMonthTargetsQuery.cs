using ErrorOr;
using MediatR;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

namespace ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;

/// <summary>A month's shop and vending targets, with every shop and vending centre that could be given one.</summary>
public sealed record GetCounterMonthTargetsQuery(DateTime Month) : IRequest<ErrorOr<CounterMonthTargets>>;

/// <summary>A month's targets as the targets page edits them.</summary>
/// <param name="VatRate">The standard VAT rate as a fraction (0.155), to work one target figure from the other.</param>
/// <param name="Outlets">Every saved target in its order, then every active shop and vending centre without one.</param>
/// <param name="Month">The first of the month the targets are for.</param>
/// <param name="DaysInMonth">Calendar days in the month.</param>
/// <param name="ProductLine">The month's units targets for the new Shamiso flavours, by shop and flavour.</param>
public sealed record CounterMonthTargets(
    DateTime Month,
    int DaysInMonth,
    decimal VatRate,
    List<CounterMonthTargetRow> Outlets,
    ProductLineTargets ProductLine);

/// <summary>The month's units targets for the followed products, one per shop per product.</summary>
/// <param name="Name">The followed products' heading: "Shamiso new flavours".</param>
/// <param name="Products">The followed products, in the tracker's order.</param>
/// <param name="Targets">Every units target saved for the month.</param>
/// <param name="UpdatedByName">Who last saved one.</param>
/// <param name="UpdatedAtUtc">When one was last saved, UTC.</param>
public sealed record ProductLineTargets(
    string Name, List<SalesTrackerProduct> Products, List<ProductLineUnitsInput> Targets, string? UpdatedByName, DateTime? UpdatedAtUtc);

/// <summary>One shop's units target for one followed product.</summary>
/// <param name="OutletCode">The shop's warehouse.</param>
/// <param name="ItemCode">The product.</param>
/// <param name="Units">The month's units.</param>
public sealed record ProductLineUnitsInput(string OutletCode, string ItemCode, decimal Units);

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
/// <param name="Vendors">A vending centre's vendors as management counts them; null when none is set.</param>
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
    DateTime? UpdatedAtUtc,
    int? Vendors = null);
