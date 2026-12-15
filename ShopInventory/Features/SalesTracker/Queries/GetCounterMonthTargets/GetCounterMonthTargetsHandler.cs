using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Vending;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

namespace ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;

public sealed class GetCounterMonthTargetsHandler(ApplicationDbContext db, IOptions<TaxSettings> tax)
    : IRequestHandler<GetCounterMonthTargetsQuery, ErrorOr<CounterMonthTargets>>
{
    public async Task<ErrorOr<CounterMonthTargets>> Handle(GetCounterMonthTargetsQuery request, CancellationToken cancellationToken)
    {
        var month = SalesTrackerCalendar.MonthOf(request.Month);
        if (month < GetSalesTrackerHandler.EarliestDay || month > GetSalesTrackerHandler.LatestDay)
        {
            return Errors.SalesTracker.DayOutOfRange;
        }

        return await LoadAsync(db, month, tax.Value.VatRate, cancellationToken);
    }

    internal static async Task<CounterMonthTargets> LoadAsync(
        ApplicationDbContext db, DateTime month, decimal vatRate, CancellationToken cancellationToken)
    {
        var saved = await db.CounterMonthTargets
            .AsNoTracking()
            .Where(target => target.Month == month)
            .ToListAsync(cancellationToken);

        var depots = await VendingDepots.LoadAsync(db, cancellationToken);
        var partnerNames = await VendingDepots.PartnerNamesAsync(db, depots.Select(depot => depot.BusinessPartnerCode), cancellationToken);
        var shops = await db.Shops
            .AsNoTracking()
            .Where(shop => shop.IsActive && shop.WarehouseCode != null && shop.WarehouseCode != "")
            .Select(shop => new { shop.WarehouseCode, shop.Name })
            .ToListAsync(cancellationToken);

        var rows = saved
            .OrderBy(target => target.Business == SaleBusinesses.Shops ? 0 : 1)
            .ThenBy(target => target.SortOrder)
            .ThenBy(target => target.Label, StringComparer.OrdinalIgnoreCase)
            .Select(target => new CounterMonthTargetRow(
                target.Business,
                target.OutletCode,
                target.Label,
                target.Business == SaleBusinesses.Vending ? DepotHint(depots, target.OutletCode) : null,
                true,
                target.TargetExclVat,
                target.TargetInclVat,
                target.TargetDays,
                target.SortOrder,
                target.UpdatedByName,
                target.UpdatedAt ?? target.CreatedAt,
                target.Vendors))
            .ToList();

        bool Has(string business, string code) =>
            rows.Any(row => row.Business == business && string.Equals(row.Code, code, StringComparison.OrdinalIgnoreCase));

        var spareShops = shops
            .GroupBy(shop => shop.WarehouseCode!.Trim().ToUpperInvariant())
            .Where(group => !Has(SaleBusinesses.Shops, group.Key))
            .Select(group => new CounterMonthTargetRow(
                SaleBusinesses.Shops, group.Key, group.First().Name.Trim(), null, false, null, null, null, 0, null, null))
            .OrderBy(row => row.Label, StringComparer.OrdinalIgnoreCase);

        var spareDepots = depots
            .Select(depot => depot.BusinessPartnerCode.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Where(code => !Has(SaleBusinesses.Vending, code))
            .Select(code => new CounterMonthTargetRow(
                SaleBusinesses.Vending, code, partnerNames.GetValueOrDefault(code) ?? code, DepotHint(depots, code), false, null, null, null, 0, null, null))
            .OrderBy(row => row.Label, StringComparer.OrdinalIgnoreCase);

        // Saved shops, spare shops, saved vending, spare vending: each business stays together.
        var ordered = rows.Where(row => row.Business == SaleBusinesses.Shops)
            .Concat(spareShops)
            .Concat(rows.Where(row => row.Business == SaleBusinesses.Vending))
            .Concat(spareDepots)
            .ToList();

        var units = await db.ProductLineMonthTargets
            .AsNoTracking()
            .Where(target => target.Month == month)
            .OrderBy(target => target.OutletCode)
            .ThenBy(target => target.ItemCode)
            .ToListAsync(cancellationToken);
        var latest = units.OrderByDescending(target => target.UpdatedAt ?? target.CreatedAt).FirstOrDefault();
        var (name, products) = await GetSalesTrackerHandler.ProductsAsync(db, cancellationToken);

        return new CounterMonthTargets(
            month, SalesTrackerCalendar.DaysIn(month), vatRate, ordered,
            new ProductLineTargets(
                name,
                products,
                units.Select(target => new ProductLineUnitsInput(target.OutletCode, target.ItemCode, target.Units)).ToList(),
                latest?.UpdatedByName,
                latest is null ? null : latest.UpdatedAt ?? latest.CreatedAt));
    }

    private static string? DepotHint(IEnumerable<VendingDepotCodeRule> depots, string code)
    {
        var warehouses = depots
            .Where(depot => string.Equals(depot.BusinessPartnerCode.Trim(), code, StringComparison.OrdinalIgnoreCase))
            .SelectMany(depot => depot.WarehouseCodes)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return warehouses.Count == 0 ? null : string.Join(", ", warehouses);
    }
}
