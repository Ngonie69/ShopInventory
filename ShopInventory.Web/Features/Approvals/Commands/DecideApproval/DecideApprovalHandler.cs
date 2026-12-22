using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Commands.DecideApproval;

/// <summary>Hands the decision to the request's source and, once it is recorded, writes it to the audit log.</summary>
public sealed class DecideApprovalHandler(
    IEnumerable<IApprovalSource> sources,
    IAuditService auditService,
    ILogger<DecideApprovalHandler> logger)
    : IRequestHandler<DecideApprovalCommand, ErrorOr<ApprovalOutcome>>
{
    public async Task<ErrorOr<ApprovalOutcome>> Handle(DecideApprovalCommand request, CancellationToken cancellationToken)
    {
        var (item, decision, caller) = request;
        if (!caller.IsInAnyRole(ApprovalSources.Info(item.Source).Roles))
        {
            return Errors.Approval.NotYours;
        }

        ErrorOr<ApprovalOutcome> outcome;
        try
        {
            outcome = await sources.First(source => source.Kind == item.Source).DecideAsync(item, decision, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not decide {Item}", item.Id);
            outcome = Errors.Approval.DecisionFailed("The decision may not have been recorded. Refresh before trying again.");
        }

        var verb = decision.Approve ? "Approved" : "Turned down";
        await auditService.LogAsync(
            AuditActions.DecideOnApprovalsInbox,
            item.Kind,
            item.Reference,
            ApprovalAudit.Details(verb, item, decision.Approve ? null : decision.Reason),
            !outcome.IsError,
            outcome.IsError ? outcome.FirstError.Description : null);
        return outcome;
    }
}
