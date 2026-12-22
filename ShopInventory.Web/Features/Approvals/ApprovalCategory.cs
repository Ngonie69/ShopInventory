namespace ShopInventory.Web.Features.Approvals;

/// <summary>The type filter's choices. Several sources may share one: a person looks for "transfers", not for where one is held.</summary>
public enum ApprovalCategory
{
    CreditNotes,
    Transfers,
    PurchaseOrders,
    WriteOffs,
    CashUps,
    PortalAccess
}
