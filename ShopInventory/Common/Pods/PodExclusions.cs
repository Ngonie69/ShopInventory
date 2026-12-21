// One source file, compiled into the API and into the Web (linked from ShopInventory.Web.csproj), so the
// POD upload page and the POD Excel report refuse the same business partners the API does.
#if SHOPINVENTORY_WEB
using ShopInventory.Web.Common;

namespace ShopInventory.Web.Common.Pods;
#else
using ShopInventory.Common.Sales;

namespace ShopInventory.Common.Pods;
#endif

public static class PodExclusions
{
    /// <summary>
    /// The shops' own selling accounts. Each shop's till sales consolidate at end of day into one SAP
    /// invoice per account, which is never delivered to anybody, so it can never carry a POD.
    /// </summary>
    /// <remarks>
    /// Both of each shop's accounts: the US dollar one, and from 2026-12-21 the ZiG one its ZiG till
    /// sales consolidate to. COR012 is Graniteside's retired ZiG account, kept for its history.
    /// </remarks>
    public static readonly IReadOnlyList<string> ShopSellingAccounts =
    [
        "CIS006",           // Factory shop, US dollar (no ZiG account)
        "COR011", "COR013", // Bulawayo, US dollar and ZiG
        "COR007", "COR014", // Graniteside, US dollar and ZiG
        "COR012",           // Graniteside, ZiG until COR014 replaced it
        "MAC009", "MAC013"  // Machipisa, US dollar and ZiG
    ];

    // After ShopSellingAccounts: static initialisers run in the order they are written, and this one reads it.
    public static readonly HashSet<string> ExcludedCardCodes = BuildExcludedCardCodes();

    /// <summary>
    /// The van sales accounts are held in one place and folded in here, since
    /// the sales reporting excludes the same accounts for its own reason and a
    /// second copy of the codes would only drift.
    /// </summary>
    private static HashSet<string> BuildExcludedCardCodes()
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MAC006", "COR006", "COR008",
            "STA040", "STA041", "STA042", "STA043", "STA044", "STA045", "STA046", "STA047", "STA048",
            "PRO030", "PRO031", "PRO032", "PRO033", "PRO034", "PRO035", "PRO036",
            "CAS004(FCA)", "DON004", "TEA006", "TEA007"
        };

        codes.UnionWith(ShopSellingAccounts);
        codes.UnionWith(VanSalesAccounts.CardCodes);
        return codes;
    }

    /// <summary>
    /// Business partner names holding any of these fragments are excluded regardless of card code.
    /// Staff loan invoices are never delivered, so they can never carry a POD.
    /// </summary>
    public static readonly string[] ExcludedCardNameFragments = ["staff loan"];

    public static bool IsExcludedCardCode(string? cardCode) =>
        !string.IsNullOrWhiteSpace(cardCode) && ExcludedCardCodes.Contains(cardCode.Trim());

    public static bool IsExcludedCardName(string? cardName) =>
        !string.IsNullOrWhiteSpace(cardName) &&
        ExcludedCardNameFragments.Any(fragment =>
            cardName.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public static bool IsExcluded(string? cardCode, string? cardName) =>
        IsExcludedCardCode(cardCode) || IsExcludedCardName(cardName);

    /// <summary>
    /// Identifies an excluded business partner by whichever field triggered the exclusion, so the
    /// message names the reason rather than an unrelated card code.
    /// </summary>
    public static string DescribeExclusion(string? cardCode, string? cardName) =>
        IsExcludedCardName(cardName)
            ? cardName!.Trim()
            : cardCode?.Trim() ?? string.Empty;
}
