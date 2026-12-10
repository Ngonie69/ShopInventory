namespace ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;

/// <summary>The body of <c>PUT api/DesktopIntegration/sales/posting-date-policy</c>.</summary>
/// <param name="AllowCustomPostingDate">The switch; omitted to keep it as saved.</param>
/// <param name="BusinessPartnerCodes">
/// The business partners whose tills it covers: empty for every partner, omitted to keep the saved list.
/// </param>
public sealed record UpdatePostingDatePolicyRequest(
    bool? AllowCustomPostingDate,
    IReadOnlyList<string>? BusinessPartnerCodes = null);
