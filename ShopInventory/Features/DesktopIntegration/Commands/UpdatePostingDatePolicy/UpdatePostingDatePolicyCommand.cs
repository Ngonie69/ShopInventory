using ErrorOr;
using MediatR;
using ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

namespace ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;

/// <summary>Lets tills choose a sale's SAP posting date, or stops them, and says whose tills.</summary>
/// <param name="AllowCustomPostingDate">The switch; null leaves it as saved.</param>
/// <param name="BusinessPartnerCodes">
/// The partners whose tills may choose. Empty means every partner; null leaves the saved list as it is.
/// </param>
/// <remarks>
/// Either may be left out so that one admin changing the partners never flips back a switch another
/// admin has just turned off, and flipping the switch never widens a list someone narrowed.
/// </remarks>
public sealed record UpdatePostingDatePolicyCommand(
    Guid CallerUserId,
    string? CallerName,
    bool? AllowCustomPostingDate,
    IReadOnlyList<string>? BusinessPartnerCodes = null
) : IRequest<ErrorOr<PostingDatePolicy>>;
