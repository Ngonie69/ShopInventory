using ErrorOr;

namespace ShopInventory.Web.Features.Approvals;

/// <summary>A source whose approved requests stay in SAP as drafts until somebody adds them.</summary>
public interface IApprovedDraftSource : IApprovalSource
{
    Task<ErrorOr<ApprovalOutcome>> AddAsync(ApprovalItem item, string clientRequestId, CancellationToken cancellationToken);
}
