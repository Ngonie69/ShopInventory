namespace ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

/// <summary>Whether a till may choose the date its sale is posted to SAP under.</summary>
/// <param name="AllowCustomPostingDate">
/// Whether the caller's own till may choose: the switch is on and covers the business partner the caller
/// sells as. Off, every till sale posts on the day it was rung up. On, the till shows a date picker and the
/// sale's SAP invoice takes the chosen day as its posting, due and document date. The till reads only this,
/// so narrowing the switch to some partners needs no till release.
/// </param>
/// <param name="TodayCat">The business day the platform counts as today, so a till never argues with it.</param>
/// <param name="UpdatedAtUtc">When an admin last changed it; null if nobody ever has.</param>
/// <param name="UpdatedBy">Who that was.</param>
/// <param name="Enabled">The switch as an admin saved it, whoever is asking. What Web → Settings shows.</param>
/// <param name="BusinessPartnerCodes">The partners whose tills it covers. Empty means every partner.</param>
public sealed record PostingDatePolicy(
    bool AllowCustomPostingDate,
    DateTime TodayCat,
    DateTime? UpdatedAtUtc,
    string? UpdatedBy,
    bool Enabled,
    IReadOnlyList<string> BusinessPartnerCodes);
