using ShopInventory.Common.Sales;
using ShopInventory.Models;

namespace ShopInventory.Features.VendingCashUps;

/// <summary>
/// The kinds of till a cash-up counts. Stored as text on <c>VendingCashUps.Source</c>.
/// </summary>
/// <remarks>
/// <para>
/// A cash-up's expected figures are the sales of its own kind only: a vending count is held against
/// <see cref="SaleSourceSystems.Vending"/> sales and a shop till's against
/// <see cref="SaleSourceSystems.ShopTill"/>. <c>CreatedBy</c> and the warehouse already narrow the sales
/// to one cashier's drawer, so in practice the other kind has nothing in it; keying on the kind anyway
/// keeps a vending count's figures exactly what they were before shop tills counted, and keeps a shop
/// count from ever picking up a vending sale.
/// </para>
/// <para>
/// The kind is decided once, from the account, when the count is first saved, and kept with it.
/// </para>
/// </remarks>
public static class VendingCashUpSources
{
    /// <summary>A cart vendor's day at a vending depot. Every count saved before shop tills is one.</summary>
    public const string Vending = "Vending";

    /// <summary>A shop till's day at its shop.</summary>
    public const string Shop = "Shop";

    public static readonly string[] All = [Vending, Shop];

    /// <summary>The till sales a cash-up of this kind is counted against.</summary>
    public static string SaleSource(string? source) =>
        string.Equals(source, Shop, StringComparison.OrdinalIgnoreCase) ? SaleSourceSystems.ShopTill : SaleSourceSystems.Vending;

    /// <summary>The kind of a sale's till, or null for a sale no cash-up counts (a van, the legacy desktop).</summary>
    public static string? ForSale(string? saleSource) => saleSource switch
    {
        SaleSourceSystems.Vending => Vending,
        SaleSourceSystems.ShopTill => Shop,
        _ => null
    };

    /// <summary>
    /// The kind of till an account counts as, or null when it is not a till account whose drawer is
    /// cashed up.
    /// </summary>
    /// <remarks>
    /// A cart vendor is vending whatever else it holds: its till stays in cart vendor mode. A shop till
    /// is an account pointed at a shop, as a <see cref="ApplicationRoles.TillOperator"/> or a legacy
    /// <see cref="ApplicationRoles.Cashier"/> — the same test <c>DesktopSalesReadScopeResolver</c>
    /// confines its takings by. A Cashier with no shop is an office cashier and has no drawer.
    /// </remarks>
    public static string? ForAccount(User user)
    {
        if (string.Equals(user.Role, ApplicationRoles.CartVendor, StringComparison.OrdinalIgnoreCase))
        {
            return Vending;
        }

        if (user.ShopId is not null
            && (string.Equals(user.Role, ApplicationRoles.TillOperator, StringComparison.OrdinalIgnoreCase)
                || string.Equals(user.Role, ApplicationRoles.Cashier, StringComparison.OrdinalIgnoreCase)))
        {
            return Shop;
        }

        return null;
    }
}

/// <summary>Which kinds of till the office reconciliation lists: <c>?source=vending|shop|all</c>.</summary>
public static class VendingCashUpSourceFilter
{
    public const string Vending = "vending";
    public const string Shop = "shop";
    public const string All = "all";

    public static readonly string[] Values = [Vending, Shop, All];

    public static bool IsKnown(string? filter) =>
        string.IsNullOrWhiteSpace(filter) || Values.Contains(filter.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The cash-up kinds a filter covers. Blank is vending, so a caller that names none sees what it always did.</summary>
    public static IReadOnlyList<string> Sources(string? filter) => filter?.Trim().ToLowerInvariant() switch
    {
        Shop => [VendingCashUpSources.Shop],
        All => VendingCashUpSources.All,
        _ => [VendingCashUpSources.Vending]
    };
}
