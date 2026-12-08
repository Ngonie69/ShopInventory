using System.Globalization;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Common;

/// <summary>
/// What /warehouse-stock shows a sales rep: SAP's stock in the dispatch and CM warehouses, one row
/// per item, across all of them or one at a time.
/// </summary>
/// <remarks>
/// <para><b>Which warehouses.</b> Every active SAP warehouse whose code starts DIS (the dispatch
/// stores: DISPCH, DISPYOG, DISPMILK, DISPICE) or CM (CMFS, CMFS1). By prefix rather than a list,
/// so a warehouse SAP adds under either prefix shows up without a release.</para>
///
/// <para><b>Which items.</b> SAP keeps a warehouse row (OITW) for every item in every warehouse, so
/// the stock read returns the whole item master for each one. An item counts as held in a warehouse
/// only when it has something on hand or committed there; an item at zero in all of them is not
/// listed.</para>
///
/// <para><b>Free to sell</b> is on hand less committed (open sales orders), the figure Stock in Hand
/// shows for Now. Quantities are in each item's own unit, so nothing is ever added across items.</para>
/// </remarks>
public static class SalesWarehouseStock
{
    /// <summary>The code prefixes of the warehouses a sales rep sells from, in the order the page groups them.</summary>
    public static readonly IReadOnlyList<string> Prefixes = ["DIS", "CM"];

    /// <summary>A batch expiring within this many days of today is flagged.</summary>
    public const int ExpiresSoonDays = 14;

    public static bool IsSalesWarehouse(string? code) =>
        GroupOf(code) is not null;

    /// <summary>The prefix a warehouse code falls under, or null for any other warehouse.</summary>
    public static string? GroupOf(string? code)
    {
        var trimmed = code?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return Prefixes.FirstOrDefault(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The active DIS and CM warehouses in SAP's list, grouped DIS first then CM, each group in code order.
    /// </summary>
    public static List<SalesWarehouse> Warehouses(IEnumerable<WarehouseDto> all) =>
        all.Where(item => item.IsActive && IsSalesWarehouse(item.WarehouseCode))
            .GroupBy(item => item.WarehouseCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => new SalesWarehouse(
                group.Key,
                group.Select(item => item.WarehouseName?.Trim()).FirstOrDefault(name => !string.IsNullOrEmpty(name)) ?? group.Key,
                GroupOf(group.Key)!))
            .OrderBy(warehouse => Prefixes.ToList().IndexOf(warehouse.Group))
            .ThenBy(warehouse => warehouse.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Every item held in at least one of the warehouses, with what each warehouse holds of it.
    /// </summary>
    /// <param name="stock">Each warehouse's rows as the stock cache returns them.</param>
    /// <param name="warehouseOrder">The order an item's holdings are listed in.</param>
    public static List<SalesStockItem> Items(
        IReadOnlyDictionary<string, IReadOnlyList<ProductDto>> stock,
        IReadOnlyList<string> warehouseOrder)
    {
        var position = warehouseOrder
            .Select((code, index) => (code, index))
            .ToDictionary(pair => pair.code, pair => pair.index, StringComparer.OrdinalIgnoreCase);

        var held = stock
            .SelectMany(warehouse => warehouse.Value
                .Where(row => !string.IsNullOrWhiteSpace(row.ItemCode))
                .Where(row => row.QuantityInStock != 0 || row.QuantityCommitted != 0)
                .Select(row => (Warehouse: warehouse.Key, Row: row)));

        return held
            .GroupBy(entry => entry.Row.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(item =>
            {
                var rows = item.Select(entry => entry.Row).ToList();
                var holdings = item
                    // One row per warehouse: the cache holds one, and a repeat would double the figure.
                    .GroupBy(entry => entry.Warehouse, StringComparer.OrdinalIgnoreCase)
                    .Select(warehouse => new SalesStockHolding(
                        warehouse.Key,
                        warehouse.First().Row.QuantityInStock,
                        warehouse.First().Row.QuantityCommitted))
                    .OrderBy(holding => position.GetValueOrDefault(holding.Warehouse, int.MaxValue))
                    .ThenBy(holding => holding.Warehouse, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return new SalesStockItem(
                    item.Key,
                    rows.Select(row => row.ItemName?.Trim()).FirstOrDefault(name => !string.IsNullOrEmpty(name)) ?? item.Key,
                    rows.Select(row => row.UoM?.Trim()).FirstOrDefault(uom => !string.IsNullOrEmpty(uom)),
                    holdings);
            })
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// An item's batches across the warehouses read, soonest expiry first; batches with no expiry last.
    /// Empty batches are left out.
    /// </summary>
    public static List<SalesStockBatch> Batches(IEnumerable<(string Warehouse, IReadOnlyList<BatchDto> Batches)> reads) =>
        reads
            .SelectMany(read => read.Batches
                .Where(batch => batch.Quantity > 0 && !string.IsNullOrWhiteSpace(batch.BatchNumber))
                .Select(batch => new SalesStockBatch(batch.BatchNumber!.Trim(), read.Warehouse, batch.Quantity, ParseDate(batch.ExpiryDate))))
            .OrderBy(batch => batch.Expiry is null)
            .ThenBy(batch => batch.Expiry)
            .ThenBy(batch => batch.Batch, StringComparer.OrdinalIgnoreCase)
            .ThenBy(batch => batch.Warehouse, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static BatchExpiry ExpiryOf(DateTime? expiry, DateTime today) => expiry switch
    {
        null => BatchExpiry.None,
        { } date when date.Date < today.Date => BatchExpiry.Expired,
        { } date when date.Date <= today.Date.AddDays(ExpiresSoonDays) => BatchExpiry.Soon,
        _ => BatchExpiry.Later
    };

    /// <summary>SAP's dates arrive as text, with or without a time part; only the day is kept.</summary>
    public static DateTime? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (DateTime.TryParseExact(trimmed[..Math.Min(10, trimmed.Length)], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            return day;
        return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.Date
            : null;
    }
}

/// <summary>A DIS or CM warehouse. <paramref name="Group"/> is the prefix it falls under.</summary>
public sealed record SalesWarehouse(string Code, string Name, string Group);

/// <summary>What one warehouse holds of an item.</summary>
public sealed record SalesStockHolding(string Warehouse, decimal OnHand, decimal Committed)
{
    public decimal Free => OnHand - Committed;
    public SalesStockStatus Status => SalesStockFigures.StatusOf(Free);
}

/// <summary>An item held in at least one DIS or CM warehouse.</summary>
public sealed record SalesStockItem(string Code, string Name, string? UoM, IReadOnlyList<SalesStockHolding> Holdings)
{
    public SalesStockHolding? In(string warehouse) =>
        Holdings.FirstOrDefault(holding => holding.Warehouse.Equals(warehouse, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The item's figures in one warehouse, or across every warehouse it is held in when
    /// <paramref name="warehouse"/> is null. Null when the warehouse does not hold it.
    /// </summary>
    public SalesStockFigures? Figures(string? warehouse)
    {
        if (warehouse is null)
            return new SalesStockFigures(Holdings.Sum(holding => holding.OnHand), Holdings.Sum(holding => holding.Committed));

        return In(warehouse) is { } holding ? new SalesStockFigures(holding.OnHand, holding.Committed) : null;
    }
}

public sealed record SalesStockFigures(decimal OnHand, decimal Committed)
{
    public decimal Free => OnHand - Committed;
    public SalesStockStatus Status => StatusOf(Free);

    public static SalesStockStatus StatusOf(decimal free) => free switch
    {
        > 0 => SalesStockStatus.Available,
        0 => SalesStockStatus.FullyCommitted,
        _ => SalesStockStatus.Oversold
    };
}

/// <summary>
/// Whether an item can be sold: some free to sell, all of it already committed to orders, or more
/// committed than is on hand.
/// </summary>
public enum SalesStockStatus { Available, FullyCommitted, Oversold }

public sealed record SalesStockBatch(string Batch, string Warehouse, decimal Quantity, DateTime? Expiry);

public enum BatchExpiry { None, Expired, Soon, Later }
