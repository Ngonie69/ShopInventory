namespace ShopInventory.Web.Features.Approvals;

/// <summary>
/// What a decision or an add did, in the words of the system that did it. <see cref="NeedsAttention"/> is a
/// decision that was recorded but did not finish: a fiscalisation that failed, a draft SAP left waiting.
/// </summary>
public sealed record ApprovalOutcome(string Message, bool NeedsAttention = false);
