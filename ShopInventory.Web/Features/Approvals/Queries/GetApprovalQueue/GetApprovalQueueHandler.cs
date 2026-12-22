using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;

namespace ShopInventory.Web.Features.Approvals.Queries.GetApprovalQueue;

public sealed class GetApprovalQueueHandler(
    IEnumerable<IApprovalSource> sources,
    ILogger<GetApprovalQueueHandler> logger)
    : IRequestHandler<GetApprovalQueueQuery, ErrorOr<ApprovalQueue>>
{
    public async Task<ErrorOr<ApprovalQueue>> Handle(GetApprovalQueueQuery request, CancellationToken cancellationToken)
    {
        var info = ApprovalSources.Info(request.Source);
        if (!request.Caller.IsInAnyRole(info.Roles))
        {
            return Errors.Approval.NotYours;
        }

        if (request.Lane == ApprovalLane.Approved && !info.HasApprovedLane)
        {
            return ApprovalQueue.Empty;
        }

        try
        {
            var read = await sources.First(source => source.Kind == request.Source).LoadAsync(request.Lane, request.Caller, cancellationToken);
            if (read.IsError)
            {
                // The page names what is missing and no more; why it is missing is kept here.
                logger.LogWarning("The approvals inbox could not read {Source}: {Reason}", request.Source, read.FirstError.Description);
            }

            return read;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not read {Source}", request.Source);
            return Errors.Approval.LoadFailed($"The {info.Plural} could not be read.");
        }
    }
}
