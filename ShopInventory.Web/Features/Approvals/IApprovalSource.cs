using ErrorOr;

namespace ShopInventory.Web.Features.Approvals;

/// <summary>
/// One kind of request the inbox gathers. A source reads and decides through the same service or command its
/// own page uses, so the rules, the scoping and the audit of a decision are that page's.
/// </summary>
public interface IApprovalSource
{
    ApprovalSourceKind Kind { get; }

    /// <summary>The requests in <paramref name="lane"/> that this caller can act on.</summary>
    Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken);

    Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken);

    Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken);
}
