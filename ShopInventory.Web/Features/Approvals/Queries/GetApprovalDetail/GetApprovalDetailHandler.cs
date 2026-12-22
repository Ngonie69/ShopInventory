using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;

namespace ShopInventory.Web.Features.Approvals.Queries.GetApprovalDetail;

public sealed class GetApprovalDetailHandler(
    IEnumerable<IApprovalSource> sources,
    ILogger<GetApprovalDetailHandler> logger)
    : IRequestHandler<GetApprovalDetailQuery, ErrorOr<ApprovalDetail>>
{
    public async Task<ErrorOr<ApprovalDetail>> Handle(GetApprovalDetailQuery request, CancellationToken cancellationToken)
    {
        if (!request.Caller.IsInAnyRole(ApprovalSources.Info(request.Item.Source).Roles))
        {
            return Errors.Approval.NotYours;
        }

        try
        {
            return await sources.First(source => source.Kind == request.Item.Source)
                .LoadDetailAsync(request.Item, request.Caller, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not read {Item}", request.Item.Id);
            return Errors.Approval.LoadFailed("This request could not be read.");
        }
    }
}
