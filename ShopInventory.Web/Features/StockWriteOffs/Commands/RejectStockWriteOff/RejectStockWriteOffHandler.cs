using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.RejectStockWriteOff;

public sealed class RejectStockWriteOffHandler(
    IStockWriteOffService writeOffService,
    ILogger<RejectStockWriteOffHandler> logger)
    : IRequestHandler<RejectStockWriteOffCommand, ErrorOr<StockWriteOffResult>>
{
    public async Task<ErrorOr<StockWriteOffResult>> Handle(
        RejectStockWriteOffCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (success, message, response) = await writeOffService.RejectAsync(request.WriteOffId, request.Remarks);
            return success && response is not null ? response : Errors.StockWriteOff.RejectFailed(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error rejecting stock write-off {Id}", request.WriteOffId);
            return Errors.StockWriteOff.RejectFailed($"Write-off {request.WriteOffId} could not be rejected.");
        }
    }
}
