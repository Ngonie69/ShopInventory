using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.InventoryTransfers;

/// <summary>
/// Who may change the lines of a held transfer, or withdraw it. The commands and the flags the web app
/// draws its buttons from both ask here, so a button is never offered for something that would be refused.
/// </summary>
public static class PendingTransferLineEditRules
{
    /// <summary>
    /// The roles let through to both; mirrors [Authorize] on PUT pending/{id}/lines and POST pending/{id}/cancel.
    /// </summary>
    private static readonly string[] EditorRoles =
        [ApplicationRoles.Admin, ApplicationRoles.StockController, ApplicationRoles.WashBay,
         ApplicationRoles.DepotController, ApplicationRoles.ShopStock];

    /// <summary>
    /// Whether <paramref name="user"/> may change the lines as the transfer stands.
    /// <paramref name="runsSource"/> is whether its source warehouse is one of theirs.
    /// </summary>
    public static bool MayEdit(PendingInventoryTransferEntity pending, User user, bool runsSource)
        => EditorRoles.Contains(user.Role, StringComparer.OrdinalIgnoreCase) && pending.Status switch
        {
            PendingInventoryTransferStatuses.AwaitingApproval => runsSource || pending.CreatedByUserId == user.Id,
            PendingInventoryTransferStatuses.Approved or PendingInventoryTransferStatuses.PostFailed => runsSource,
            _ => false
        };

    /// <summary>Whether <paramref name="user"/> may withdraw the transfer while it waits for approval.</summary>
    public static bool MayWithdraw(PendingInventoryTransferEntity pending, User user)
        => pending.Status == PendingInventoryTransferStatuses.AwaitingApproval &&
           EditorRoles.Contains(user.Role, StringComparer.OrdinalIgnoreCase) &&
           (pending.CreatedByUserId == user.Id ||
            string.Equals(user.Role, ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="user"/> may raise a quantity or add an item while the transfer waits.
    /// Whoever else can change it may be one of its approvers, and an increase of theirs would leave
    /// them unable to approve it.
    /// </summary>
    public static bool MayAskForMoreWhileWaiting(PendingInventoryTransferEntity pending, User user)
        => pending.CreatedByUserId == user.Id ||
           string.Equals(user.Role, ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase);
}
