namespace ShopInventory.Web.Features.PostingDatePolicy;

/// <summary>Whether a till may choose the date its sale is posted to SAP under, as the API reports it.</summary>
/// <param name="AllowCustomPostingDate">Whether the signed-in account's own till may choose. Not the switch.</param>
/// <param name="Enabled">The switch as an admin saved it.</param>
/// <param name="BusinessPartnerCodes">The business partners whose tills it covers. Empty means every partner.</param>
public sealed record PostingDatePolicySettings(
    bool AllowCustomPostingDate,
    DateTime TodayCat,
    DateTime? UpdatedAtUtc,
    string? UpdatedBy,
    bool Enabled,
    IReadOnlyList<string>? BusinessPartnerCodes)
{
    /// <summary>The covered partners; empty means every partner.</summary>
    public IReadOnlyList<string> Partners => BusinessPartnerCodes ?? [];

    public bool CoversEveryBusinessPartner => Partners.Count == 0;
}
