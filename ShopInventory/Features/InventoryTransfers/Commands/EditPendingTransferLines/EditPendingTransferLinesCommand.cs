using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.InventoryTransfers.Commands.EditPendingTransferLines;

/// <summary>
/// Changes the lines of a transfer that has not reached SAP, whether it is waiting for approval or
/// approved: lowers, raises or takes out a line, or adds an item.
/// </summary>
/// <remarks>
/// The usual case is a depot a few units short: SAP refuses the whole transfer for one line asking
/// 720 against 715 on hand, and before this the only ways out were to post without that line or to
/// withdraw the lot. Asking for less keeps every approval given so far. Raising a line or adding an
/// item goes past what the approvers signed off, so it clears their approvals and asks them again.
/// <para>
/// While the transfer still waits, asking for more is for the person who raised it, or an
/// administrator. Anyone else who may change it could be one of its approvers, and would be approving
/// their own increase or, barred from that, leaving the transfer without an approver.
/// </para>
/// </remarks>
/// <param name="LinesVersion">
/// The version of the lines the person was shown. The change is refused when they have changed since;
/// null applies it to whatever is there, for callers that do not send one.
/// </param>
public sealed record EditPendingTransferLinesCommand(
    Guid PendingTransferId,
    Guid UserId,
    IReadOnlyList<EditPendingTransferLineDto> Lines,
    string? Reason,
    IReadOnlyList<AddPendingTransferLineDto>? AddedLines = null,
    string? LinesVersion = null) : IRequest<ErrorOr<PendingInventoryTransferDecisionResponseDto>>;
