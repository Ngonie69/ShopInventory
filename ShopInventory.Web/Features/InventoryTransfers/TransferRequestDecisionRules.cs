using ShopInventory.Web.Data;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.InventoryTransfers;

/// <summary>
/// Whether a person is offered a decision on a transfer request's approval stage. The Transfers page and the
/// approvals inbox both ask this. Mirrors <c>InventoryTransferApprovalService.CanAdvance</c>; the server
/// decides either way.
/// </summary>
public static class TransferRequestDecisionRules
{
    /// <param name="Role">The person's own role, not one they hold additionally.</param>
    public sealed record Person(Guid? UserId, string? Role, IReadOnlySet<string> Warehouses)
    {
        public bool IsAdmin => string.Equals(Role, UserRoles.Admin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Open in SAP, and not turned down, generated or cancelled here.</summary>
    public static bool IsConvertible(InventoryTransferRequestDto? request)
    {
        if (request == null) return false;
        var status = request.DocumentStatus?.ToLower();
        var approvalStatus = request.ApprovalStatus?.ToLower();
        return (status == null || status == "open" || status == "bost_open") &&
               (approvalStatus == null || approvalStatus == "pending" || approvalStatus == "approved");
    }

    /// <summary>
    /// The server refuses a person's approval of a request they raised; this hides the button. An
    /// administrator is the exception: what they raise is approved as they raise it, and one they
    /// raised before that rule still waits on them, so they may approve it.
    /// </summary>
    public static bool IsOwn(InventoryTransferRequestDto? request, Person person)
        => request?.OriginatorUserId is { } originator && person.UserId == originator && !person.IsAdmin;

    public static bool CanDecideStage(InventoryTransferRequestDto? request, ApprovalStageProgressModel stage, Person person)
    {
        if (!IsConvertible(request) || !string.Equals(stage.Status, "Pending", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(person.Role)) return false;
        if (IsOwn(request, person)) return false;
        if (person.UserId.HasValue &&
            stage.Decisions.Any(x => x.AuthorizerUserId == person.UserId.Value)) return false;
        if (person.IsAdmin) return true;
        var holdsStage = (person.UserId.HasValue && stage.AuthorizerUserIds.Contains(person.UserId.Value)) ||
                         stage.AuthorizerRoles.Contains(person.Role, StringComparer.OrdinalIgnoreCase);
        return holdsStage && CoversWaitingWarehouse(stage, person);
    }

    /// <summary>
    /// On a stage tied to one end of the transfer, whether the user is assigned to a warehouse there
    /// that still waits — the receiving owner's stage asks each warehouse's own people, and a stock
    /// officer elsewhere must not be offered a button the server then refuses.
    /// </summary>
    private static bool CoversWaitingWarehouse(ApprovalStageProgressModel stage, Person person)
    {
        var scoped = !string.Equals(stage.WarehouseScope, ApprovalWarehouseScopes.Any, StringComparison.OrdinalIgnoreCase) &&
                     stage.ScopeWarehouses.Count > 0;
        if (!scoped) return true;
        var waiting = stage.WarehouseProgress.Count > 0
            ? stage.WarehouseProgress.Where(item => string.Equals(item.Status, "Pending", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.WarehouseCode)
            : stage.ScopeWarehouses;
        return waiting.Any(person.Warehouses.Contains);
    }
}
