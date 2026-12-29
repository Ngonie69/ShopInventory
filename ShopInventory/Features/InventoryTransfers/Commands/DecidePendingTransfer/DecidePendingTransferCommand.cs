using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.InventoryTransfers.Commands.DecidePendingTransfer;

/// <summary>
/// Records an approval decision (Approved or NotApproved) against a direct inventory transfer
/// that is being held pending approval. The final approval posts the transfer to SAP.
/// </summary>
/// <param name="LinesVersion">
/// The version of the lines the person was shown. The decision is refused when the lines have changed
/// since; null decides on whatever is there, for callers that do not send one.
/// </param>
public sealed record DecidePendingTransferCommand(
    Guid PendingTransferId,
    Guid UserId,
    string Decision,
    Guid? StageId = null,
    string? Remarks = null,
    string? LinesVersion = null) : IRequest<ErrorOr<PendingInventoryTransferDecisionResponseDto>>;
