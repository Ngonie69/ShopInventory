using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.Vending;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

/// <summary>
/// Reads a month's targets and the shop and vending tills' sales to the day asked for, and works the
/// tracker out from them.
/// </summary>
/// <remarks>
/// <para>
/// The sales are the tills' own, scoped as the daily sales report scopes them: a shop by the warehouse it
/// rang the sale up at, a vending centre by the depot's business partner the settlement was billed to,
/// van sales by neither. Dollars, VAT included, before credit notes. A sale counts on the SAP posting
/// day its till chose, if it chose one, as every sales report does (DesktopSaleEntity.PostingDate).
/// </para>
/// <para>
/// The followed products are the members of the "Shamiso new flavours" report product group, so a new
/// flavour added there under Reports joins the tracker without a release. Should the group be gone, the
/// four flavours it was seeded with stand in.
/// </para>
/// <para>
/// Every product's lines are read, for the top products; an item is named as the item master names it, or
/// as its sale line described it.
/// </para>
/// </remarks>
public sealed class GetSalesTrackerHandler(ApplicationDbContext db, TimeProvider? clock = null)
    : IRequestHandler<GetSalesTrackerQuery, ErrorOr<SalesTrackerReport>>
{
    public const string ProductLinesGroupName = "Shamiso new flavours";

    internal static readonly SalesTrackerProduct[] DefaultProducts =
    [
        new("ICS024", "5 Litre Shamiso Vanilla"),
        new("ICS025", "5 Litre Shamiso Blueberry"),
        new("ICS026", "5 Litre Shamiso Bubblegum"),
        new("ICS027", "5 Litre Shamiso Banana")
    ];

    public static readonly DateTime EarliestDay = new(2020, 1, 1);
    public static readonly DateTime LatestDay = new(2100, 12, 31);

    public async Task<ErrorOr<SalesTrackerReport>> Handle(GetSalesTrackerQuery request, CancellationToken cancellationToken)
    {
        var day = request.AsOf.Date;
        if (day < EarliestDay || day > LatestDay)
        {
            return Errors.SalesTracker.DayOutOfRange;
        }

        var facts = await ReadAsync(day, cancellationToken);
        return SalesTrackerBuilder.Build(day, facts, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
    }

    internal async Task<SalesTrackerFacts> ReadAsync(DateTime day, CancellationToken cancellationToken)
    {
        var month = SalesTrackerCalendar.MonthOf(day);
        var next = day.AddDays(1);

        var targets = (await db.CounterMonthTargets
                .AsNoTracking()
                .Where(target => target.Month == month)
                .ToListAsync(cancellationToken))
            .Select(target => new SalesTrackerTargetFact(
                target.Business, Key(target.OutletCode), target.Label.Trim(), target.TargetExclVat, target.TargetInclVat, target.TargetDays, target.SortOrder,
                target.Vendors))
            .ToList();

        var sales = db.DesktopSales
            .AsNoTracking()
            .Where(sale => (sale.PostingDate ?? sale.DocDate) >= month && (sale.PostingDate ?? sale.DocDate) < next)
            .AtCounters();

        var takings = (await sales
                .GroupBy(sale => new
                {
                    Date = (sale.PostingDate ?? sale.DocDate).Date,
                    sale.SourceSystem,
                    sale.WarehouseCode,
                    sale.CardCode,
                    sale.RouteCustomerCode,
                    sale.Currency
                })
                .Select(group => new
                {
                    group.Key.Date,
                    group.Key.SourceSystem,
                    group.Key.WarehouseCode,
                    group.Key.CardCode,
                    group.Key.RouteCustomerCode,
                    group.Key.Currency,
                    VendorName = group.Max(sale => sale.RouteCustomerName),
                    Total = group.Sum(sale => sale.TotalAmount),
                    Invoices = group.Count()
                })
                .ToListAsync(cancellationToken))
            .Select(row =>
            {
                var business = SaleBusinesses.Of(row.SourceSystem);
                return new SalesTrackerTakingsFact(
                    row.Date,
                    business,
                    OutletKey(business, row.WarehouseCode, row.CardCode),
                    business == SaleBusinesses.Vending ? Key(row.RouteCustomerCode) : null,
                    row.VendorName,
                    row.Currency,
                    row.Total,
                    row.Invoices);
            })
            .ToList();

        var (productLinesName, products) = await ProductsAsync(cancellationToken);

        // From the lines up, a plain join to their sale: the counters only, as AtCounters reads them.
        var lineRows = await db.DesktopSaleLines
                .AsNoTracking()
                .Where(line => (line.Sale.PostingDate ?? line.Sale.DocDate) >= month && (line.Sale.PostingDate ?? line.Sale.DocDate) < next)
                .Where(line => line.Sale.SourceSystem == null
                    || (line.Sale.SourceSystem != SaleSourceSystems.VanSales && line.Sale.SourceSystem != SaleSourceSystems.VanSalesOnline))
                .Select(line => new
                {
                    Date = (line.Sale.PostingDate ?? line.Sale.DocDate).Date,
                    line.Sale.SourceSystem,
                    line.Sale.WarehouseCode,
                    line.Sale.CardCode,
                    line.Sale.Currency,
                    ItemCode = line.ItemCode.Trim().ToUpper(),
                    line.ItemDescription,
                    line.Quantity,
                    line.LineTotal
                })
                .GroupBy(line => new { line.Date, line.SourceSystem, line.WarehouseCode, line.CardCode, line.Currency, line.ItemCode })
                .Select(group => new
                {
                    group.Key.Date,
                    group.Key.SourceSystem,
                    group.Key.WarehouseCode,
                    group.Key.CardCode,
                    group.Key.Currency,
                    group.Key.ItemCode,
                    ItemName = group.Max(line => line.ItemDescription),
                    Quantity = group.Sum(line => line.Quantity),
                    NetValue = group.Sum(line => line.LineTotal)
                })
                .ToListAsync(cancellationToken);

        var lines = lineRows
            .Select(row =>
            {
                var business = SaleBusinesses.Of(row.SourceSystem);
                return new SalesTrackerLineFact(
                    row.Date, business, OutletKey(business, row.WarehouseCode, row.CardCode), row.ItemCode, row.Currency, row.Quantity, row.NetValue);
            })
            .ToList();

        var itemNames = await ItemNamesAsync(lineRows.Select(row => (row.ItemCode, row.ItemName)).ToList(), cancellationToken);

        // One name per warehouse, an active shop's first, as the daily sales report names them.
        var shopNames = (await db.Shops.AsNoTracking()
                .Select(shop => new { shop.WarehouseCode, shop.Name, shop.IsActive })
                .ToListAsync(cancellationToken))
            .Where(shop => !string.IsNullOrWhiteSpace(shop.WarehouseCode))
            .GroupBy(shop => Key(shop.WarehouseCode))
            .ToDictionary(group => group.Key, group => group.OrderByDescending(shop => shop.IsActive).First().Name.Trim(), StringComparer.OrdinalIgnoreCase);

        var partners = takings.Where(fact => fact.Business == SaleBusinesses.Vending).Select(fact => fact.Outlet)
            .Concat(targets.Where(target => target.Business == SaleBusinesses.Vending).Select(target => target.Code))
            .Where(code => code.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var partnerNames = await VendingDepots.PartnerNamesAsync(db, partners, cancellationToken);

        var vendorsOnFile = partners.Count == 0
            ? []
            : await db.RouteCustomers.AsNoTracking()
                .Where(customer => partners.Contains(customer.AssignedBusinessPartnerCode.Trim().ToUpper()))
                .Select(customer => new { customer.AssignedBusinessPartnerCode, customer.Code, customer.Name, customer.Surname, customer.IsActive })
                .ToListAsync(cancellationToken);

        var activeVendors = vendorsOnFile
            .Where(vendor => vendor.IsActive)
            .GroupBy(vendor => Key(vendor.AssignedBusinessPartnerCode))
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var vendorNames = vendorsOnFile
            .GroupBy(vendor => Key(vendor.Code))
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(vendor => vendor.IsActive).Select(vendor => $"{vendor.Name} {vendor.Surname}".Trim()).First(),
                StringComparer.Ordinal);

        var onFile = vendorsOnFile
            .Where(vendor => vendor.IsActive && !string.IsNullOrWhiteSpace(vendor.Code))
            .Select(vendor => new SalesTrackerVendorOnFile(
                Key(vendor.AssignedBusinessPartnerCode), Key(vendor.Code), $"{vendor.Name} {vendor.Surname}".Trim()))
            .ToList();

        var unitsTargets = (await db.ProductLineMonthTargets
                .AsNoTracking()
                .Where(target => target.Month == month)
                .ToListAsync(cancellationToken))
            .Select(target => new SalesTrackerUnitsTargetFact(Key(target.OutletCode), Key(target.ItemCode), target.Units))
            .ToList();

        return new SalesTrackerFacts(
            targets, takings, lines, productLinesName, products, shopNames, partnerNames, activeVendors, vendorNames, itemNames,
            onFile, unitsTargets);
    }

    /// <summary>Each item sold named as the item master names it, else as a sale line described it.</summary>
    private async Task<Dictionary<string, string>> ItemNamesAsync(
        List<(string ItemCode, string? Described)> sold, CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var codes = sold.Select(item => item.ItemCode).Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count == 0)
        {
            return names;
        }

        var master = await db.Products.AsNoTracking()
            .Where(product => codes.Contains(product.ItemCode.Trim().ToUpper()))
            .Select(product => new { product.ItemCode, product.ItemName })
            .ToListAsync(cancellationToken);

        foreach (var item in master.Where(item => !string.IsNullOrWhiteSpace(item.ItemName)))
        {
            names.TryAdd(Key(item.ItemCode), item.ItemName!.Trim());
        }

        foreach (var item in sold.Where(item => !string.IsNullOrWhiteSpace(item.Described)))
        {
            names.TryAdd(item.ItemCode, item.Described!.Trim());
        }

        return names;
    }

    private Task<(string Name, List<SalesTrackerProduct> Products)> ProductsAsync(CancellationToken cancellationToken) =>
        ProductsAsync(db, cancellationToken);

    /// <summary>The followed products: the item members of the Shamiso group, in item-code order.</summary>
    internal static async Task<(string Name, List<SalesTrackerProduct> Products)> ProductsAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var group = (await db.ReportProductGroups
                .AsNoTracking()
                .Include(candidate => candidate.Members)
                .Where(candidate => candidate.IsActive)
                .ToListAsync(cancellationToken))
            .FirstOrDefault(candidate => string.Equals(candidate.Name.Trim(), ProductLinesGroupName, StringComparison.OrdinalIgnoreCase));

        var members = group?.Members
            .Where(member => member.Kind == ReportProductGroupMemberKind.Item && !string.IsNullOrWhiteSpace(member.Code))
            .GroupBy(member => Key(member.Code))
            .Select(member => new SalesTrackerProduct(member.Key, member.First().Name?.Trim() is { Length: > 0 } name ? name : member.Key))
            .OrderBy(product => product.ItemCode, StringComparer.Ordinal)
            .ToList();

        return members is { Count: > 0 }
            ? (group!.Name.Trim(), members)
            : (ProductLinesGroupName, DefaultProducts.ToList());
    }

    private static string OutletKey(string business, string? warehouse, string? cardCode) =>
        business == SaleBusinesses.Vending ? Key(cardCode) : Key(warehouse);

    private static string Key(string? code) => code?.Trim().ToUpperInvariant() ?? string.Empty;
}
