namespace ShopInventory.Web.Features.Approvals;

/// <summary>Where a waiting request is read from, and so which system records the decision on it.</summary>
public enum ApprovalSourceKind
{
    /// <summary>A/R credit memos SAP holds for approval.</summary>
    CreditNotes,

    /// <summary>Credits a till asked for against its own sale.</summary>
    TillCredits,

    /// <summary>Transfer and transfer request drafts SAP holds for approval.</summary>
    HeldTransfers,

    /// <summary>Transfers raised in this app and held by its own approval process.</summary>
    Transfers,

    /// <summary>Open SAP transfer requests at one of the caller's approval stages.</summary>
    TransferRequests,

    /// <summary>Changes proposed to a transfer request.</summary>
    TransferRequestChanges,

    PurchaseOrders,

    /// <summary>Stock a till asked to have written off.</summary>
    WriteOffs,

    /// <summary>Broken stock a van brought back, waiting to be counted.</summary>
    Breakages,

    /// <summary>Vending and shop cash-ups waiting for an administrator.</summary>
    CashUps,

    /// <summary>Customers who signed themselves up on the portal.</summary>
    PortalAccess
}
