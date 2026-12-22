namespace ShopInventory.Web.Features.Approvals;

/// <summary>What a request still needs from the caller.</summary>
public enum ApprovalLane
{
    /// <summary>A decision.</summary>
    Waiting,

    /// <summary>SAP approved it and holds it as a draft until somebody adds it.</summary>
    Approved
}
