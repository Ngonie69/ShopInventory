using ShopInventory.Common.Idempotency;
using ShopInventory.DTOs;

namespace ShopInventory.Features.InventoryTransfers;

/// <summary>
/// One holder at a time for a held transfer-request change. Deciding it and withdrawing it both take
/// this, so a change cannot be withdrawn while an approval is writing it to SAP.
/// </summary>
internal static class PendingRequestEditClaim
{
    internal const string Scope = "pending-transfer-request-edit";

    /// <summary>The claim's id, or null when somebody else holds it.</summary>
    internal static async Task<long?> TryAcquireAsync(
        IIdempotencyRequestStore store, Guid editId, CancellationToken cancellationToken)
    {
        // Never completed, only released, so there is no earlier answer to replay.
        var acquired = await store.TryAcquireAsync<PendingTransferRequestEditDecisionResponseDto>(
            Scope, editId.ToString(), new { PendingEditId = editId }, cancellationToken);
        return acquired.Outcome == IdempotencyAcquireOutcome.Acquired ? acquired.RequestId : null;
    }

    internal static async Task ReleaseAsync(IIdempotencyRequestStore store, long? claimId, ILogger logger)
    {
        if (claimId is not { } id) return;
        try { await store.ReleaseAsync(id, CancellationToken.None); }
        catch (Exception exception) { logger.LogWarning(exception, "Failed to release a transfer request change's claim"); }
    }
}
