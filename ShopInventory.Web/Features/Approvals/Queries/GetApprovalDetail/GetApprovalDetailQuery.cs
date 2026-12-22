using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Approvals.Queries.GetApprovalDetail;

public sealed record GetApprovalDetailQuery(ApprovalItem Item, ApprovalCaller Caller) : IRequest<ErrorOr<ApprovalDetail>>;
