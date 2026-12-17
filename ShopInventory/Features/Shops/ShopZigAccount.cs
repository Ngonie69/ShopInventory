namespace ShopInventory.Features.Shops;

/// <summary>
/// The rules for a shop's ZiG business partner, shared by opening and editing a shop.
/// </summary>
public static class ShopZigAccount
{
    /// <summary>Trimmed, or null for a blank value: a shop that does not sell in ZiG.</summary>
    public static string? Normalise(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Trim();

    /// <summary>
    /// Whether the ZiG account named is the shop's dollar account. Refused, because a partner's
    /// invoices and payments are in one currency, and ZiG sales on the dollar account are what the
    /// separate account exists to stop.
    /// </summary>
    public static bool IsDollarAccount(string? zigCode, string? businessPartnerCode) =>
        Normalise(zigCode) is { } zig &&
        string.Equals(zig, businessPartnerCode?.Trim(), StringComparison.OrdinalIgnoreCase);
}
