using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.PostingDatePolicy.Commands.UpdatePostingDatePolicy;

/// <summary>Lets tills choose a sale's SAP posting date, or stops them, and says whose tills.</summary>
/// <param name="AllowCustomPostingDate">The switch; null leaves it as saved.</param>
/// <param name="BusinessPartnerCodes">
/// The business partners whose tills may choose. Empty means every partner; null leaves the saved list.
/// </param>
/// <remarks>
/// Settings sends only the half it changed, so a page open since before another admin's save does not
/// put that admin's change back.
/// </remarks>
public sealed record UpdatePostingDatePolicyCommand(bool? AllowCustomPostingDate, IReadOnlyList<string>? BusinessPartnerCodes)
    : IRequest<ErrorOr<PostingDatePolicySettings>>;
