using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.VanSalesDocuments.Commands.CloseUnsignedVanSale;

/// <summary>
/// Close an online van sale that never signed as not a sale, from its drawer. The API refuses one that has a
/// receipt, is in SAP or its queue, or may still be signing, and from then on refuses to sign it on a resend.
/// </summary>
/// <param name="Reference">The van order.</param>
/// <param name="Reason">Why it is not a sale, in the administrator's words.</param>
public sealed record CloseUnsignedVanSaleCommand(string Reference, string Reason) : IRequest<ErrorOr<Success>>;
