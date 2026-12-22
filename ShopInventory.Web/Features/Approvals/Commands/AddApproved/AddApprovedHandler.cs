using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Commands.AddApproved;

public sealed class AddApprovedHandler(
    IEnumerable<IApprovalSource> sources,
    IAuditService auditService,
    ILogger<AddApprovedHandler> logger)
    : IRequestHandler<AddApprovedCommand, ErrorOr<ApprovalOutcome>>
{
    public async Task<ErrorOr<ApprovalOutcome>> Handle(AddApprovedCommand request, CancellationToken cancellationToken)
    {
        if (!request.Caller.IsInAnyRole(ApprovalSources.Info(request.Item.Source).Roles))
        {
            return Errors.Approval.NotYours;
        }

        if (sources.First(source => source.Kind == request.Item.Source) is not IApprovedDraftSource source)
        {
            return Errors.Approval.NotAddable;
        }

        ErrorOr<ApprovalOutcome> outcome;
        try
        {
            outcome = await source.AddAsync(request.Item, request.ClientRequestId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not add {Item}", request.Item.Id);
            outcome = Errors.Approval.DecisionFailed("SAP may not have added this. Refresh before trying again.");
        }

        await auditService.LogAsync(
            AuditActions.DecideOnApprovalsInbox,
            request.Item.Kind,
            request.Item.Reference,
            ApprovalAudit.Details("Added", request.Item, null),
            !outcome.IsError,
            outcome.IsError ? outcome.FirstError.Description : null);
        return outcome;
    }
}
