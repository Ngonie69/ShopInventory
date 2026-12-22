using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Approvals.Commands.DecideApproval;

public sealed record DecideApprovalCommand(ApprovalItem Item, ApprovalDecision Decision, ApprovalCaller Caller)
    : IRequest<ErrorOr<ApprovalOutcome>>;
