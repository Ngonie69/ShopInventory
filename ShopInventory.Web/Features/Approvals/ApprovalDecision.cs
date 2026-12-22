namespace ShopInventory.Web.Features.Approvals;

/// <param name="Approve">True to approve, false to turn down.</param>
/// <param name="Reason">Why; always given when turning down.</param>
/// <param name="Token">The detail's <see cref="ApprovalDetail.Token"/>.</param>
/// <param name="ClientRequestId">One per press, so a repeated send is answered once.</param>
public sealed record ApprovalDecision(bool Approve, string? Reason, string? Token, string ClientRequestId);
