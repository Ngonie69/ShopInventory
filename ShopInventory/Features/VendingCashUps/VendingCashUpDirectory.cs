using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Features.Vending;

namespace ShopInventory.Features.VendingCashUps;

/// <summary>
/// The names a cash-up is shown under: the cashier, and the place their warehouse belongs to — the
/// vending depot for a vending count, the shop for a shop till's.
/// </summary>
public sealed class VendingCashUpDirectory
{
    private readonly Dictionary<Guid, (string Username, string Name, string? PartnerCode, int? ShopId)> _cashiers;
    private readonly Dictionary<string, string> _partnerByWarehouse;
    private readonly Dictionary<string, string> _partnerNames;
    private readonly List<(int Id, string Name, string PartnerCode, string WarehouseCode)> _shops;

    private VendingCashUpDirectory(
        Dictionary<Guid, (string Username, string Name, string? PartnerCode, int? ShopId)> cashiers,
        Dictionary<string, string> partnerByWarehouse,
        Dictionary<string, string> partnerNames,
        List<(int Id, string Name, string PartnerCode, string WarehouseCode)> shops)
    {
        _cashiers = cashiers;
        _partnerByWarehouse = partnerByWarehouse;
        _partnerNames = partnerNames;
        _shops = shops;
    }

    public static async Task<VendingCashUpDirectory> LoadAsync(
        ApplicationDbContext context,
        IReadOnlyCollection<Guid> cashierIds,
        CancellationToken cancellationToken)
    {
        var ids = cashierIds.Distinct().ToList();
        var users = ids.Count == 0
            ? []
            : await context.Users
                .AsNoTracking()
                .Where(user => ids.Contains(user.Id))
                .Select(user => new { user.Id, user.Username, user.FirstName, user.LastName, user.AssignedBusinessPartnerCode, user.ShopId })
                .ToListAsync(cancellationToken);

        var cashiers = users.ToDictionary(
            user => user.Id,
            user => (user.Username, Name: DisplayName(user.FirstName, user.LastName, user.Username),
                PartnerCode: user.AssignedBusinessPartnerCode?.Trim(), user.ShopId));

        var partnerByWarehouse = await VendingDepots.PartnerByWarehouseAsync(context, cancellationToken);
        var partnerCodes = partnerByWarehouse.Values
            .Concat(cashiers.Values.Select(cashier => cashier.PartnerCode).Where(code => code is not null).Select(code => code!))
            .ToList();
        var partnerNames = await VendingDepots.PartnerNamesAsync(context, partnerCodes, cancellationToken);

        // Every shop, closed ones included: a count outlives the shop being open. There are a handful.
        var shops = (await context.Shops
                .AsNoTracking()
                .Select(shop => new { shop.Id, shop.Name, shop.Code, shop.BusinessPartnerCode, shop.WarehouseCode })
                .ToListAsync(cancellationToken))
            .Select(shop => (shop.Id,
                Name: string.IsNullOrWhiteSpace(shop.Name) ? shop.Code : shop.Name.Trim(),
                PartnerCode: shop.BusinessPartnerCode?.Trim() ?? string.Empty,
                WarehouseCode: shop.WarehouseCode?.Trim() ?? string.Empty))
            .ToList();

        return new VendingCashUpDirectory(cashiers, partnerByWarehouse, partnerNames, shops);
    }

    public bool KnowsCashier(Guid cashierId) => _cashiers.ContainsKey(cashierId);

    public string Username(Guid cashierId, string? fallback = null) =>
        _cashiers.TryGetValue(cashierId, out var cashier) ? cashier.Username : fallback ?? cashierId.ToString();

    public string Name(Guid cashierId, string? fallback = null) =>
        _cashiers.TryGetValue(cashierId, out var cashier) ? cashier.Name : fallback ?? cashierId.ToString();

    /// <summary>The depot a warehouse is the vending point of, else the cashier's own business partner.</summary>
    public string? PartnerCode(string warehouseCode, Guid cashierId) =>
        _partnerByWarehouse.TryGetValue(warehouseCode, out var partner)
            ? partner
            : _cashiers.TryGetValue(cashierId, out var cashier) ? cashier.PartnerCode : null;

    /// <summary>
    /// The business partner a cash-up of this kind is filed under: the vending depot's, or the shop's.
    /// </summary>
    public string? PartnerCode(string source, string warehouseCode, Guid cashierId)
    {
        if (source != VendingCashUpSources.Shop)
        {
            return PartnerCode(warehouseCode, cashierId);
        }

        var shop = Shop(warehouseCode, cashierId);
        return shop is { PartnerCode.Length: > 0 } ? shop.Value.PartnerCode : null;
    }

    public string? PartnerName(string? partnerCode) =>
        partnerCode is not null && _partnerNames.TryGetValue(partnerCode, out var name) ? name : null;

    /// <summary>
    /// What the place is called: the depot's business partner name for a vending count, the shop's name
    /// for a shop till's. Shown where the reconciliation says "depot".
    /// </summary>
    public string? PlaceName(string source, string? partnerCode, string warehouseCode, Guid cashierId) =>
        source == VendingCashUpSources.Shop
            ? Shop(warehouseCode, cashierId)?.Name
            : PartnerName(partnerCode);

    /// <summary>
    /// The shop a till's warehouse belongs to: the cashier's own shop when it sells from that warehouse,
    /// else the one shop that does. Each shop has a warehouse of its own, so there is only ever one.
    /// </summary>
    private (int Id, string Name, string PartnerCode, string WarehouseCode)? Shop(string warehouseCode, Guid cashierId)
    {
        var matching = _shops
            .Where(shop => string.Equals(shop.WarehouseCode, warehouseCode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (_cashiers.TryGetValue(cashierId, out var cashier) && cashier.ShopId is { } shopId)
        {
            foreach (var shop in matching)
            {
                if (shop.Id == shopId)
                {
                    return shop;
                }
            }
        }

        return matching.Count == 1 ? matching[0] : null;
    }

    public static string DisplayName(string? firstName, string? lastName, string username)
    {
        var name = $"{firstName?.Trim()} {lastName?.Trim()}".Trim();
        return name.Length == 0 ? username : name;
    }
}
