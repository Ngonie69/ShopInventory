using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Approvals.Commands.AddApproved;

/// <summary>Adds an approved SAP draft as its document.</summary>
public sealed record AddApprovedCommand(ApprovalItem Item, string ClientRequestId, ApprovalCaller Caller) : IRequest<ErrorOr<ApprovalOutcome>>;
