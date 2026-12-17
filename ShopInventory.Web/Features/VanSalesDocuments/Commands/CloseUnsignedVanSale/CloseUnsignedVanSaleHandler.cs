using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.CloseUnsignedVanSale;

/// <summary>Sends the close to the API and hands back its own answer.</summary>
public sealed class CloseUnsignedVanSaleHandler(
    IVanSalesDocumentService documents,
    ILogger<CloseUnsignedVanSaleHandler> logger
) : IRequestHandler<CloseUnsignedVanSaleCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(
        CloseUnsignedVanSaleCommand request,
        CancellationToken cancellationToken)
    {
        var error = await documents.CloseUnsignedSaleAsync(request.Reference, request.Reason.Trim(), cancellationToken);

        if (error is not null)
        {
            logger.LogWarning("Van sale {Reference} was not closed as not a sale: {Error}", request.Reference, error);
            return Errors.VanSalesDocument.CloseFailed(error);
        }

        logger.LogInformation("Van sale {Reference} closed as not a sale from the drawer", request.Reference);
        return Result.Success;
    }
}
