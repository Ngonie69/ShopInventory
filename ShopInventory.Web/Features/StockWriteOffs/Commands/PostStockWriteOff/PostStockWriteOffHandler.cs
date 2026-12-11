using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.PostStockWriteOff;

public sealed class PostStockWriteOffHandler(
    IStockWriteOffService writeOffService,
    ILogger<PostStockWriteOffHandler> logger)
    : IRequestHandler<PostStockWriteOffCommand, ErrorOr<StockWriteOffResult>>
{
    public async Task<ErrorOr<StockWriteOffResult>> Handle(
        PostStockWriteOffCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (success, message, response) = await writeOffService.PostAsync(request.WriteOffId, request.Remarks);
            return success && response is not null ? response : Errors.StockWriteOff.PostFailed(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error posting stock write-off {Id}", request.WriteOffId);
            return Errors.StockWriteOff.PostFailed($"Write-off {request.WriteOffId} could not be posted to SAP.");
        }
    }
}
