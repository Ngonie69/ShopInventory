using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Approvals.Queries.GetApprovalQueue;

/// <summary>
/// One source's share of the inbox. The page asks for each separately, so a slow or absent SAP holds up its own
/// rows and nobody else's.
/// </summary>
public sealed record GetApprovalQueueQuery(ApprovalSourceKind Source, ApprovalLane Lane, ApprovalCaller Caller)
    : IRequest<ErrorOr<ApprovalQueue>>;
