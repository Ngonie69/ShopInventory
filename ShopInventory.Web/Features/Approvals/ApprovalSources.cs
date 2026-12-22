using ShopInventory.Web.Data;

namespace ShopInventory.Web.Features.Approvals;

/// <summary>
/// The sources the inbox reads, in the order it asks them, and who each one is for.
/// </summary>
/// <remarks>
/// Not here on purpose: sales orders and quotations, which their own team works on their own lists, and factory
/// transfers, which are accepted against a physical count.
/// </remarks>
public static class ApprovalSources
{
    public static IReadOnlyList<ApprovalSourceInfo> All { get; } =
    [
        new(ApprovalSourceKind.Transfers, ApprovalCategory.Transfers, "transfers held by this app",
            UserRoles.InventoryTransferRoles, false, false, "/inventory-transfers", "Transfers"),
        new(ApprovalSourceKind.TransferRequestChanges, ApprovalCategory.Transfers, "changes to transfer requests",
            UserRoles.InventoryTransferRoles, false, false, "/inventory-transfers", "Transfers"),
        new(ApprovalSourceKind.WriteOffs, ApprovalCategory.WriteOffs, "stock write-offs",
            UserRoles.StockWriteOffPostRoles, false, false, "/stock-write-offs", "Stock Write-offs"),
        new(ApprovalSourceKind.Breakages, ApprovalCategory.WriteOffs, "market breakages",
            UserRoles.MarketBreakageRoles, false, false, "/market-breakages", "Market Breakages"),
        new(ApprovalSourceKind.TillCredits, ApprovalCategory.CreditNotes, "till credits",
            UserRoles.Admin, false, false, "/desktop-credit-notes", "Shop & Vending Credits"),
        new(ApprovalSourceKind.PurchaseOrders, ApprovalCategory.PurchaseOrders, "purchase orders",
            UserRoles.PurchasingRoles, false, false, "/purchase-orders", "Purchase Orders"),
        new(ApprovalSourceKind.CashUps, ApprovalCategory.CashUps, "cash-ups",
            UserRoles.Admin, false, false, "/vending/reconciliation", "Reconciliation"),
        new(ApprovalSourceKind.PortalAccess, ApprovalCategory.PortalAccess, "portal access requests",
            UserRoles.Admin, false, false, "/customer-portal-management", "Customer Portal"),
        new(ApprovalSourceKind.CreditNotes, ApprovalCategory.CreditNotes, "credit notes held in SAP",
            UserRoles.CreditNoteApprovalRoles, true, true, "/credit-notes/approvals", "Credit Note Approvals"),
        new(ApprovalSourceKind.HeldTransfers, ApprovalCategory.Transfers, "transfers held in SAP",
            UserRoles.SapTransferApprovalRoles, true, true, "/inventory-transfers/sap-approvals", "SAP-Held Transfers"),
        new(ApprovalSourceKind.TransferRequests, ApprovalCategory.Transfers, "transfer requests",
            UserRoles.InventoryTransferRoles, true, false, "/inventory-transfers", "Transfers")
    ];

    public static ApprovalSourceInfo Info(ApprovalSourceKind kind) => All.First(source => source.Kind == kind);

    /// <summary>The sources this person can act on.</summary>
    public static IReadOnlyList<ApprovalSourceInfo> For(ApprovalCaller caller) =>
        All.Where(source => caller.IsInAnyRole(source.Roles)).ToList();

    public static string Label(ApprovalCategory category) => category switch
    {
        ApprovalCategory.CreditNotes => "Credit notes",
        ApprovalCategory.Transfers => "Transfers",
        ApprovalCategory.PurchaseOrders => "Purchase orders",
        ApprovalCategory.WriteOffs => "Write-offs",
        ApprovalCategory.CashUps => "Cash-ups",
        ApprovalCategory.PortalAccess => "Portal access",
        _ => category.ToString()
    };
}
