using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.MarketBreakages.Commands.ConfirmMarketBreakage;

/// <summary>
/// The office's count for every line of a report and the go-ahead to transfer it, with
/// <c>AddedLines</c>: products it counted off the van that the rep did not report, empty when none.
/// </summary>
public sealed record ConfirmMarketBreakageCommand(
    int BreakageId,
    IReadOnlyList<ConfirmMarketBreakageLineDto> Lines,
    IReadOnlyList<AddMarketBreakageLineDto> AddedLines,
    string? Remarks,
    Guid UserId) : IRequest<ErrorOr<MarketBreakageDecisionResultDto>>;
