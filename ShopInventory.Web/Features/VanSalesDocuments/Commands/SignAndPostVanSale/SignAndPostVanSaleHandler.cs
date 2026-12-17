using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.SignAndPostVanSale;

/// <summary>Sends the signing to the API and hands back its own sentence.</summary>
public sealed class SignAndPostVanSaleHandler(
    IVanSalesDocumentService documents,
    ILogger<SignAndPostVanSaleHandler> logger
) : IRequestHandler<SignAndPostVanSaleCommand, ErrorOr<string>>
{
    public async Task<ErrorOr<string>> Handle(
        SignAndPostVanSaleCommand request,
        CancellationToken cancellationToken)
    {
        var result = await documents.SignAndPostAsync(request.Reference, cancellationToken);

        if (!result.Succeeded)
        {
            logger.LogWarning("Van sale {Reference} was not signed from the drawer: {Error}", request.Reference, result.Message);
            return Errors.VanSalesDocument.SignAndPostFailed(result.Message);
        }

        logger.LogInformation("Van sale {Reference} signed from the drawer: {Message}", request.Reference, result.Message);
        return result.Message;
    }
}
