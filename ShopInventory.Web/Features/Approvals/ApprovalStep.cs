namespace ShopInventory.Web.Features.Approvals;

/// <summary>One step of the approval path.</summary>
public sealed record ApprovalStep(string Who, string What, bool Waiting = false);
