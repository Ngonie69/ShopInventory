namespace ShopInventory.DTOs;

/// <summary>
/// Opening a shop.
/// </summary>
/// <remarks>
/// The codes are taken as given rather than checked against SAP, which is how the user management
/// create path already treats the same three values. They reach here from pickers populated out of
/// the master data cache, so a code that is not real cannot ordinarily be sent; adding an SAP
/// round-trip would make opening a shop fail whenever SAP is briefly unreachable, in exchange for
/// catching only a hand-crafted request.
/// </remarks>
public class CreateShopRequest
{
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string BusinessPartnerCode { get; set; } = string.Empty;

    /// <summary>
    /// The business partner the shop's ZiG sales are invoiced to and priced from, e.g. COR013. Optional:
    /// a shop without one cannot sell in ZiG.
    /// </summary>
    public string? ZigBusinessPartnerCode { get; set; }

    public string WarehouseCode { get; set; } = string.Empty;

    public string? CostCentreCode { get; set; }

    /// <summary>The warehouse the shop's tills request stock from. Optional.</summary>
    public string? SupplyingWarehouseCode { get; set; }
}
