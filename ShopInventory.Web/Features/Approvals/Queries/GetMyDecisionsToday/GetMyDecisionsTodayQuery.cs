using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;

/// <summary>What this person decided on the inbox since midnight, newest first.</summary>
public sealed record GetMyDecisionsTodayQuery(ApprovalCaller Caller) : IRequest<ErrorOr<IReadOnlyList<DecisionToday>>>;
