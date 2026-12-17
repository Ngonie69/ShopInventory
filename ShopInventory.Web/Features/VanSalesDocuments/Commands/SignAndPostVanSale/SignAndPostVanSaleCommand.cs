using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.SignAndPostVanSale;

/// <summary>
/// Sign an online van sale the handset left unsigned, and post it to SAP, from its drawer. The API checks the
/// van's stock again first, asks the device for an existing receipt before signing, and answers with what
/// became of it.
/// </summary>
/// <param name="Reference">The van order.</param>
public sealed record SignAndPostVanSaleCommand(string Reference) : IRequest<ErrorOr<string>>;
